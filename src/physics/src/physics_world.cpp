#include <atlantis/physics/physics_world.h>

#include "character_controller.h"
#include "contact_reconciler.h"
#include "joint_constraints.h"
#include "jolt_runtime.h"
#include "ragdoll_and_vehicle.h"
#include "shape_cooking.h"
#include "snapshot_and_digest.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>
#include <tuple>
#include <unordered_map>
#include <utility>
#include <vector>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Jolt.h>
#include <Jolt/Core/JobSystemSingleThreaded.h>
#include <Jolt/Core/JobSystemThreadPool.h>
#include <Jolt/Core/TempAllocator.h>
#include <Jolt/Physics/StateRecorderImpl.h>
#include <Jolt/Physics/Body/BodyCreationSettings.h>
#include <Jolt/Physics/Body/BodyFilter.h>
#include <Jolt/Physics/Body/BodyInterface.h>
#include <Jolt/Physics/Body/BodyLock.h>
#include <Jolt/Physics/Character/CharacterVirtual.h>
#include <Jolt/Physics/Collision/CastResult.h>
#include <Jolt/Physics/Collision/CollideShape.h>
#include <Jolt/Physics/Collision/CollisionCollectorImpl.h>
#include <Jolt/Physics/Collision/CollisionDispatch.h>
#include <Jolt/Physics/Collision/CollisionGroup.h>
#include <Jolt/Physics/Collision/ContactListener.h>
#include <Jolt/Physics/Collision/EstimateCollisionResponse.h>
#include <Jolt/Physics/Collision/GroupFilter.h>
#include <Jolt/Physics/Collision/NarrowPhaseQuery.h>
#include <Jolt/Physics/Collision/RayCast.h>
#include <Jolt/Physics/Collision/Shape/BoxShape.h>
#include <Jolt/Physics/Collision/Shape/CapsuleShape.h>
#include <Jolt/Physics/Collision/Shape/SphereShape.h>
#include <Jolt/Physics/Collision/ShapeCast.h>
#include <Jolt/Physics/PhysicsSettings.h>
#include <Jolt/Physics/PhysicsSystem.h>
#endif

namespace atlantis::physics {

namespace {

std::atomic<std::uint32_t> g_nextWorldId{1u};

[[nodiscard]] bool isFinite3(const std::array<float, 3>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

[[nodiscard]] bool isFinite4(const std::array<float, 4>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]) && std::isfinite(v[3]);
}

[[nodiscard]] bool tryNormalizeVec3(const std::array<float, 3>& v, std::array<float, 3>& out) noexcept {
  if (!isFinite3(v)) return false;
  const double lenSq = static_cast<double>(v[0]) * v[0] + static_cast<double>(v[1]) * v[1] +
                       static_cast<double>(v[2]) * v[2];
  if (!(lenSq > 1e-12)) return false;
  const double invLen = 1.0 / std::sqrt(lenSq);
  out = {static_cast<float>(v[0] * invLen), static_cast<float>(v[1] * invLen), static_cast<float>(v[2] * invLen)};
  return true;
}

[[nodiscard]] bool tryNormalizeQuat(const std::array<float, 4>& q, std::array<float, 4>& out) noexcept {
  if (!isFinite4(q)) return false;
  const double lenSq = static_cast<double>(q[0]) * q[0] + static_cast<double>(q[1]) * q[1] +
                       static_cast<double>(q[2]) * q[2] + static_cast<double>(q[3]) * q[3];
  if (!(lenSq > 1e-12)) return false;
  const double invLen = 1.0 / std::sqrt(lenSq);
  out = {static_cast<float>(q[0] * invLen), static_cast<float>(q[1] * invLen),
         static_cast<float>(q[2] * invLen), static_cast<float>(q[3] * invLen)};
  return true;
}

[[nodiscard]] bool isUnitScale(const std::array<float, 3>& s) noexcept {
  if (!isFinite3(s)) return false;
  constexpr float kEps = 1e-4f;
  return std::fabs(s[0] - 1.0f) <= kEps && std::fabs(s[1] - 1.0f) <= kEps && std::fabs(s[2] - 1.0f) <= kEps;
}

[[nodiscard]] bool isValidShapeParams(ShapeKind kind, const std::array<float, 3>& params) noexcept {
  switch (kind) {
    case ShapeKind::Box:
      return isFinite3(params) && params[0] > 0.0f && params[1] > 0.0f && params[2] > 0.0f;
    case ShapeKind::Sphere:
      return std::isfinite(params[0]) && params[0] > 0.0f;
    case ShapeKind::Capsule:
      return std::isfinite(params[0]) && params[0] > 0.0f && std::isfinite(params[1]) && params[1] > 0.0f;
    case ShapeKind::ConvexHull:
    case ShapeKind::TriangleMesh:
    case ShapeKind::HeightField:
    case ShapeKind::Compound:
      return true;
  }
  return false;
}

[[nodiscard]] bool isComplexShapeKind(ShapeKind kind) noexcept {
  return kind == ShapeKind::ConvexHull || kind == ShapeKind::TriangleMesh ||
         kind == ShapeKind::HeightField || kind == ShapeKind::Compound;
}

[[nodiscard]] bool queryHitLess(const PhysicsQueryHit& lhs, const PhysicsQueryHit& rhs) noexcept {
  if (lhs.distance != rhs.distance) return lhs.distance < rhs.distance;
  const int e = detail::compareEntityRef(lhs.entity, rhs.entity);
  if (e != 0) return e < 0;
  return std::tie(lhs.body.slot, lhs.body.generation, lhs.colliderId, lhs.subShapeId) <
         std::tie(rhs.body.slot, rhs.body.generation, rhs.colliderId, rhs.subShapeId);
}

#if ATLANTIS_PHYSICS_HAS_JOLT

// Explicit 3-ObjectLayer / 2-BroadPhaseLayer mapping (Spec 0348 R2 / ADR 0382 D1).
namespace layers {
static constexpr JPH::ObjectLayer kStaticSolid = 0u;
static constexpr JPH::ObjectLayer kMoving = 1u;
static constexpr JPH::ObjectLayer kStaticSensor = 2u;
static constexpr JPH::ObjectLayer kNumLayers = 3u;
}  // namespace layers

namespace broadphase_layers {
static constexpr JPH::BroadPhaseLayer kNonMoving(0u);
static constexpr JPH::BroadPhaseLayer kMoving(1u);
static constexpr JPH::uint kNumLayers = 2u;
}  // namespace broadphase_layers

class P1ObjectLayerPairFilter final : public JPH::ObjectLayerPairFilter {
 public:
  bool ShouldCollide(JPH::ObjectLayer a, JPH::ObjectLayer b) const override {
    switch (a) {
      case layers::kStaticSolid:
      case layers::kStaticSensor:
        return b == layers::kMoving;
      case layers::kMoving:
        return b == layers::kStaticSolid || b == layers::kMoving || b == layers::kStaticSensor;
      default:
        return false;
    }
  }
};

class P1BroadPhaseLayerInterface final : public JPH::BroadPhaseLayerInterface {
 public:
  P1BroadPhaseLayerInterface() {
    map_[layers::kStaticSolid] = broadphase_layers::kNonMoving;
    map_[layers::kMoving] = broadphase_layers::kMoving;
    map_[layers::kStaticSensor] = broadphase_layers::kNonMoving;
  }

  JPH::uint GetNumBroadPhaseLayers() const override { return broadphase_layers::kNumLayers; }

  JPH::BroadPhaseLayer GetBroadPhaseLayer(JPH::ObjectLayer layer) const override {
    return map_[layer < layers::kNumLayers ? layer : layers::kStaticSolid];
  }

#if defined(JPH_EXTERNAL_PROFILE) || defined(JPH_PROFILE_ENABLED)
  const char* GetBroadPhaseLayerName(JPH::BroadPhaseLayer layer) const override {
    switch (static_cast<JPH::BroadPhaseLayer::Type>(layer)) {
      case 0u:
        return "NON_MOVING";
      case 1u:
        return "MOVING";
      default:
        return "UNKNOWN";
    }
  }
#endif

 private:
  JPH::BroadPhaseLayer map_[layers::kNumLayers];
};

class P1ObjectVsBroadPhaseLayerFilter final : public JPH::ObjectVsBroadPhaseLayerFilter {
 public:
  bool ShouldCollide(JPH::ObjectLayer a, JPH::BroadPhaseLayer b) const override {
    switch (a) {
      case layers::kStaticSolid:
      case layers::kStaticSensor:
        return b == broadphase_layers::kMoving;
      case layers::kMoving:
        return true;
      default:
        return false;
    }
  }
};

// Full 32-bit symmetric (layerBits, collisionMask) filter stored in JPH::CollisionGroup (ADR 0382 D1).
class BitmaskGroupFilter final : public JPH::GroupFilter {
 public:
  JPH_OVERRIDE_NEW_DELETE

  bool CanCollide(const JPH::CollisionGroup& a, const JPH::CollisionGroup& b) const override {
    const std::uint32_t layerA = a.GetGroupID();
    const std::uint32_t maskA = a.GetSubGroupID();
    const std::uint32_t layerB = b.GetGroupID();
    const std::uint32_t maskB = b.GetSubGroupID();
    return ((layerA & maskB) != 0u) && ((layerB & maskA) != 0u);
  }
};

// Non-reentrant native ContactListener collecting raw POD contact snapshots only (Spec 0348 R4 / ADR 0382 D3, ADR 0390 D2).
class P1ContactListener final : public JPH::ContactListener {
 public:
  void clearStepBuffers() {
    std::lock_guard<std::mutex> lock(mutex_);
    addedAndPersisted_.clear();
    removed_.clear();
  }

  void addDisabledBodyPair(std::uint64_t pairKey) {
    ++disabledBodyPairs_[pairKey];
    hasDisabledPairs_.store(true, std::memory_order_release);
  }

  void removeDisabledBodyPair(std::uint64_t pairKey) {
    auto it = disabledBodyPairs_.find(pairKey);
    if (it == disabledBodyPairs_.end()) return;
    if (it->second <= 1u) {
      disabledBodyPairs_.erase(it);
    } else {
      --it->second;
    }
    hasDisabledPairs_.store(!disabledBodyPairs_.empty(), std::memory_order_release);
  }

  JPH::ValidateResult OnContactValidate(const JPH::Body& inBody1,
                                        const JPH::Body& inBody2,
                                        JPH::RVec3Arg,
                                        const JPH::CollideShapeResult&) override {
    if (hasDisabledPairs_.load(std::memory_order_acquire)) {
      const std::uint64_t key =
          detail::makeBodyPairKey(inBody1.GetID().GetIndexAndSequenceNumber(), inBody2.GetID().GetIndexAndSequenceNumber());
      if (disabledBodyPairs_.find(key) != disabledBodyPairs_.end()) {
        return JPH::ValidateResult::RejectAllContactsForThisBodyPair;
      }
    }
    return JPH::ValidateResult::AcceptAllContactsForThisBodyPair;
  }

  void OnContactAdded(const JPH::Body& inBody1,
                      const JPH::Body& inBody2,
                      const JPH::ContactManifold& inManifold,
                      JPH::ContactSettings& ioSettings) override {
    recordContact(inBody1, inBody2, inManifold, ioSettings);
  }

  void OnContactPersisted(const JPH::Body& inBody1,
                          const JPH::Body& inBody2,
                          const JPH::ContactManifold& inManifold,
                          JPH::ContactSettings& ioSettings) override {
    recordContact(inBody1, inBody2, inManifold, ioSettings);
  }

  void OnContactRemoved(const JPH::SubShapeIDPair& inSubShapePair) override {
    detail::RawContactRemoval rem{};
    rem.bodyId1 = inSubShapePair.GetBody1ID().GetIndexAndSequenceNumber();
    rem.bodyId2 = inSubShapePair.GetBody2ID().GetIndexAndSequenceNumber();
    rem.subShapeId1 = inSubShapePair.GetSubShapeID1().GetValue();
    rem.subShapeId2 = inSubShapePair.GetSubShapeID2().GetValue();
    std::lock_guard<std::mutex> lock(mutex_);
    removed_.push_back(rem);
  }

  const std::vector<detail::RawContactSnapshot>& addedAndPersisted() const noexcept { return addedAndPersisted_; }
  const std::vector<detail::RawContactRemoval>& removed() const noexcept { return removed_; }

 private:
  void recordContact(const JPH::Body& inBody1,
                     const JPH::Body& inBody2,
                     const JPH::ContactManifold& inManifold,
                     const JPH::ContactSettings& inSettings) {
    if (inSettings.mIsSensor || inBody1.IsSensor() || inBody2.IsSensor()) return;

    detail::RawContactSnapshot snap{};
    snap.bodyId1 = inBody1.GetID().GetIndexAndSequenceNumber();
    snap.bodyId2 = inBody2.GetID().GetIndexAndSequenceNumber();
    snap.subShapeId1 = inManifold.mSubShapeID1.GetValue();
    snap.subShapeId2 = inManifold.mSubShapeID2.GetValue();
    const JPH::RVec3 pt = inManifold.mRelativeContactPointsOn1.empty()
                              ? inManifold.mBaseOffset
                              : inManifold.GetWorldSpaceContactPointOn1(0u);
    snap.point = {static_cast<float>(pt.GetX()), static_cast<float>(pt.GetY()), static_cast<float>(pt.GetZ())};
    snap.normal = {inManifold.mWorldSpaceNormal.GetX(), inManifold.mWorldSpaceNormal.GetY(),
                   inManifold.mWorldSpaceNormal.GetZ()};
    snap.penetrationDepth = inManifold.mPenetrationDepth;

    JPH::CollisionEstimationResult est{};
    JPH::EstimateCollisionResponse(inBody1, inBody2, inManifold, est, inSettings, /*inMinVelocityForRestitution=*/1.0f,
                                   /*inNumIterations=*/4u);
    float totalImpulse = 0.0f;
    for (float imp : est.mContactImpulse) {
      if (std::isfinite(imp) && imp > 0.0f) totalImpulse += imp;
    }
    snap.normalImpulse = totalImpulse;

    std::lock_guard<std::mutex> lock(mutex_);
    addedAndPersisted_.push_back(snap);
  }

  std::mutex mutex_;
  std::vector<detail::RawContactSnapshot> addedAndPersisted_;
  std::vector<detail::RawContactRemoval> removed_;
  std::atomic<bool> hasDisabledPairs_{false};
  std::unordered_map<std::uint64_t, std::uint32_t> disabledBodyPairs_;
};

[[nodiscard]] JPH::ShapeSettings::ShapeResult createJoltShape(ShapeKind kind,
                                                              const std::array<float, 3>& params) {
  switch (kind) {
    case ShapeKind::Box: {
      const float minHalf = std::min({params[0], params[1], params[2]});
      const float convexRadius = std::min(JPH::cDefaultConvexRadius, minHalf * 0.5f);
      JPH::BoxShapeSettings s(JPH::Vec3(params[0], params[1], params[2]), convexRadius);
      s.SetEmbedded();
      return s.Create();
    }
    case ShapeKind::Sphere: {
      JPH::SphereShapeSettings s(params[0]);
      s.SetEmbedded();
      return s.Create();
    }
    case ShapeKind::Capsule: {
      // Jolt CapsuleShapeSettings takes (inHalfHeightOfCylinder, inRadius).
      JPH::CapsuleShapeSettings s(params[1], params[0]);
      s.SetEmbedded();
      return s.Create();
    }
    case ShapeKind::ConvexHull:
    case ShapeKind::TriangleMesh:
    case ShapeKind::HeightField:
    case ShapeKind::Compound:
      break;
  }
  return JPH::ShapeSettings::ShapeResult{};
}

[[nodiscard]] std::string formatUpdateError(JPH::EPhysicsUpdateError err) {
  std::string out = "Jolt PhysicsSystem::Update error:";
  const auto bits = static_cast<std::uint32_t>(err);
  if ((bits & static_cast<std::uint32_t>(JPH::EPhysicsUpdateError::ManifoldCacheFull)) != 0u)
    out += " ManifoldCacheFull";
  if ((bits & static_cast<std::uint32_t>(JPH::EPhysicsUpdateError::BodyPairCacheFull)) != 0u)
    out += " BodyPairCacheFull";
  if ((bits & static_cast<std::uint32_t>(JPH::EPhysicsUpdateError::ContactConstraintsFull)) != 0u)
    out += " ContactConstraintsFull";
  return out;
}

#endif  // ATLANTIS_PHYSICS_HAS_JOLT

}  // namespace

struct PhysicsWorld::Impl {
#if ATLANTIS_PHYSICS_HAS_JOLT
  // Declared FIRST so it is destroyed LAST, strictly after PhysicsSystem and all Jolt allocations.
  std::shared_ptr<detail::JoltRuntimeLease> runtimeLease;
#endif
  std::uint32_t worldId = 0u;
  std::thread::id ownerThread = std::this_thread::get_id();
  PhysicsWorldConfig config{};
  std::uint32_t resolvedWorkerThreads = 0u;

#if ATLANTIS_PHYSICS_HAS_JOLT
  P1BroadPhaseLayerInterface bpLayerInterface;
  P1ObjectVsBroadPhaseLayerFilter objVsBpFilter;
  P1ObjectLayerPairFilter objLayerPairFilter;
  JPH::RefConst<JPH::GroupFilter> bitmaskGroupFilter;
  P1ContactListener contactListener;
  std::unique_ptr<JPH::TempAllocatorImplWithMallocFallback> tempAllocator;
  std::unique_ptr<JPH::JobSystem> jobSystem;
  std::unique_ptr<JPH::PhysicsSystem> physicsSystem;

  struct SlotEntry {
    std::uint32_t generation = 0u;
    bool occupied = false;
    bool inBroadPhase = false;
    bool isTrigger = false;
    bool isCharacterInnerProxy = false;
    bool isRagdollPart = false;
    bool wasActiveLastStep = false;
    bool teleportedSinceLastStep = false;
    bool forceEmitNextStep = false;
    bool hasPendingKinematicTarget = false;
    MotionType motionType = MotionType::Static;
    std::uint32_t layerBits = 1u;
    std::uint32_t collisionMask = 0xFFFFFFFFu;
    std::uint32_t tagId = 0u;
    std::uint32_t colliderId = 0u;
    std::uint64_t geometryHash = 0u;
    std::array<float, 3> pendingForce{0.0f, 0.0f, 0.0f};
    std::array<float, 3> kinematicTargetPos{0.0f, 0.0f, 0.0f};
    std::array<float, 4> kinematicTargetRot{0.0f, 0.0f, 0.0f, 1.0f};
    EntityRef entity{};
    JPH::BodyID joltId{};
  };

  struct ShapeSlotEntry {
    std::uint32_t generation = 0u;
    bool occupied = false;
    ShapeKind kind = ShapeKind::ConvexHull;
    bool isDynamicCompatible = false;
    std::uint64_t geometryHash = 0u;
    JPH::ShapeRefC shape;
  };

  struct CharacterSlotEntry {
    std::uint32_t generation = 0u;
    bool occupied = false;
    bool enableInnerBody = true;
    bool inheritGroundVelocity = true;
    bool pushDynamicBodies = true;
    bool syncTransformToWorld = true;
    bool hasPendingControl = false;
    bool teleportedSinceLastStep = false;
    float radius = 0.35f;
    float height = 1.80f;
    float maxSlopeRadians = 0.78539816f;
    float maxStepHeight = 0.40f;
    float stickToFloorStepDown = 0.50f;
    float coyoteTimer = 0.0f;
    float jumpBufferTimer = 0.0f;
    float lastGravityFactor = 1.0f;
    float lastAirControl = 0.35f;
    float lastJumpSpeed = 8.0f;
    float lastCoyoteTime = 0.12f;
    float lastJumpBufferTime = 0.12f;
    std::uint32_t layerBits = 2u;
    std::uint32_t collisionMask = 0xFFFFFFFFu;
    std::uint32_t tagId = 0u;
    std::uint32_t colliderId = 0u;
    std::uint32_t identityRawId = 0u;
    BodyHandle innerBodyHandle{};
    EntityRef entity{};
    CharacterControlInput pendingControl{};
    CharacterState latestState{};
    JPH::Ref<JPH::CharacterVirtual> character;
  };

  struct JointSlotEntry {
    std::uint32_t generation = 0u;
    bool occupied = false;
    bool broken = false;
    bool configDisablesCollision = false;
    bool activeDisabledPair = false;
    JointKind kind = JointKind::Fixed;
    BodyHandle bodyA{};
    BodyHandle bodyB{};
    EntityRef entityA{};
    EntityRef entityB{};
    std::uint32_t tagId = 0u;
    std::uint64_t disabledPairKey = 0u;
    std::uint64_t bindingHash = 0u;
    float breakForce = 0.0f;
    float breakTorque = 0.0f;
    JointState latestState{};
    JPH::Ref<JPH::TwoBodyConstraint> constraint;
  };

  struct RagdollSlotEntry {
    std::uint32_t generation = 0u;
    bool occupied = false;
    bool inPhysicsSystem = false;
    bool hasPendingControl = false;
    RagdollMode mode = RagdollMode::Dynamic;
    std::uint32_t tagId = 0u;
    std::uint32_t partCount = 0u;
    std::uint64_t structureHash = 0u;
    std::vector<std::uint32_t> partBodySlots;
    std::vector<EntityRef> partEntities;
    std::vector<std::uint64_t> disabledPairKeys;
    std::vector<RagdollPartPose> targetPoses;
    std::vector<RagdollPartPose> pendingControlPoses;
    std::vector<RagdollPartState> latestPoses;
    RagdollControlInput pendingControl{};
    JPH::Ref<JPH::Ragdoll> ragdoll;
  };

  class VehicleWheelBodyFilter final : public JPH::BodyFilter {
   public:
    VehicleWheelBodyFilter(const Impl* impl, JPH::BodyID chassisJoltId, std::uint32_t wheelMask) noexcept
        : impl_(impl), chassisJoltId_(chassisJoltId), wheelMask_(wheelMask) {}

    bool ShouldCollide(const JPH::BodyID& inBodyID) const override {
      if (inBodyID == chassisJoltId_) return false;
      const SlotEntry* other = impl_->tryResolveJoltBody(inBodyID);
      if (other == nullptr || !other->inBroadPhase || other->isTrigger) return false;
      return (other->layerBits & wheelMask_) != 0u;
    }

   private:
    const Impl* impl_;
    JPH::BodyID chassisJoltId_;
    std::uint32_t wheelMask_;
  };

  struct VehicleSlotEntry {
    std::uint32_t generation = 0u;
    bool occupied = false;
    bool hasPendingControl = false;
    std::uint32_t tagId = 0u;
    BodyHandle chassisBody{};
    EntityRef chassisEntity{};
    std::uint32_t wheelCollisionMask = 0xFFFFFFFFu;
    std::uint64_t configHash = 0u;
    std::vector<EntityRef> wheelEntities;
    VehicleControlInput pendingControl{};
    VehicleState latestState{};
    std::vector<VehicleWheelState> latestWheelStates;
    std::unique_ptr<VehicleWheelBodyFilter> wheelBodyFilter;
    JPH::Ref<JPH::VehicleCollisionTester> collisionTester;
    JPH::Ref<JPH::VehicleConstraint> constraint;
  };

  std::vector<SlotEntry> slots;
  std::vector<std::uint32_t> freeSlots;
  std::vector<ShapeSlotEntry> shapeSlots;
  std::vector<std::uint32_t> freeShapeSlots;
  std::vector<CharacterSlotEntry> characterSlots;
  std::vector<std::uint32_t> freeCharacterSlots;
  std::vector<JointSlotEntry> jointSlots;
  std::vector<std::uint32_t> freeJointSlots;
  std::vector<RagdollSlotEntry> ragdollSlots;
  std::vector<std::uint32_t> freeRagdollSlots;
  std::vector<VehicleSlotEntry> vehicleSlots;
  std::vector<std::uint32_t> freeVehicleSlots;
  std::uint32_t nextCharacterId = 0u;
  std::uint32_t nextConstraintPriority = 1u;
  JPH::CharacterVsCharacterCollisionSimple charVsCharCollision;
  std::vector<std::int32_t> joltIndexToSlot;
  std::unordered_map<std::uint32_t, detail::CachedBodyIdentity> bodyIdIdentityMap;
  std::vector<std::uint32_t> retiredBodyIds;
  std::vector<std::uint32_t> destroyedBodyIds;
  detail::ContactTriggerReconciler reconciler;

  std::uint32_t liveCount = 0u;
  std::uint32_t lastActiveDynamicCount = 0u;
  bool hasStepped = false;
  std::uint64_t lastTickIndex = 0u;
  std::uint64_t stepCount = 0u;
  std::vector<BodyState> lastChanges;
  std::vector<PhysicsEvent> lastEvents;
  std::vector<CharacterState> lastCharacterStates;

  // Reusable scratch buffers for zero-allocation steady-state validation, queries, and triggers.
  std::vector<PhysicsCommandV2> scratchV1Convert;
  std::vector<PhysicsCommandV3> scratchV2Convert;
  std::vector<std::uint8_t> scratchDestroyed;
  std::vector<std::uint8_t> scratchEnabled;
  std::vector<std::pair<std::uint32_t, std::uint32_t>> scratchTriggerPairs;
  std::vector<detail::RawContactSnapshot> scratchMergedContacts;
  std::vector<detail::RawContactRemoval> scratchMergedRemovals;
  std::vector<detail::RawContactSnapshot> scratchCharContacts;
  std::vector<detail::RawContactRemoval> scratchCharRemovals;
  mutable std::vector<PhysicsQueryHit> scratchAllQueryHits;
  mutable std::vector<PhysicsQueryHit> scratchSingleQueryHits;
  mutable std::vector<PhysicsQueryRange> scratchQueryRanges;
  mutable std::vector<DebugLineSegment> scratchDebugLines;
  mutable std::vector<std::uint8_t> scratchSnapshotBytes;

  ~Impl() {
    // 1. Remove VehicleConstraints + StepListeners first so Jolt never dereferences a destroyed chassis Body* (ADR 0393 D2).
    for (VehicleSlotEntry& vs : vehicleSlots) {
      if (vs.occupied && vs.constraint != nullptr) {
        if (physicsSystem) {
          physicsSystem->RemoveStepListener(vs.constraint.GetPtr());
          physicsSystem->RemoveConstraint(vs.constraint.GetPtr());
        }
        vs.constraint->SetVehicleCollisionTester(nullptr);
        vs.constraint = nullptr;
        vs.collisionTester = nullptr;
        vs.wheelBodyFilter.reset();
      }
      vs.occupied = false;
    }
    vehicleSlots.clear();
    // 2. Remove Ragdolls cleanly (Ragdoll::~Ragdoll destroys all limb bodies automatically; ADR 0393 D1).
    for (RagdollSlotEntry& rs : ragdollSlots) {
      if (rs.occupied && rs.ragdoll != nullptr) {
        if (rs.inPhysicsSystem && physicsSystem) {
          rs.ragdoll->RemoveFromPhysicsSystem(/*inLockBodies=*/false);
          rs.inPhysicsSystem = false;
        }
        for (std::uint64_t pk : rs.disabledPairKeys) {
          contactListener.removeDisabledBodyPair(pk);
        }
        for (std::uint32_t bSlot : rs.partBodySlots) {
          if (bSlot < slots.size()) {
            slots[bSlot].occupied = false;
            slots[bSlot].inBroadPhase = false;
            slots[bSlot].isRagdollPart = false;
            slots[bSlot].joltId = JPH::BodyID();
          }
        }
        rs.ragdoll = nullptr;
      }
      rs.occupied = false;
    }
    ragdollSlots.clear();
    // 3. Remove all TwoBodyConstraints so Jolt never dereferences a destroyed Body* (ADR 0390 D1).
    for (JointSlotEntry& js : jointSlots) {
      if (js.occupied && js.constraint != nullptr) {
        if (physicsSystem) physicsSystem->RemoveConstraint(js.constraint.GetPtr());
        if (js.activeDisabledPair) {
          contactListener.removeDisabledBodyPair(js.disabledPairKey);
          js.activeDisabledPair = false;
        }
        js.constraint = nullptr;
      }
      js.occupied = false;
    }
    jointSlots.clear();
    // 4. Destroy all CharacterVirtual instances while PhysicsSystem is still alive (~CharacterVirtual destroys mInnerBodyID).
    for (CharacterSlotEntry& cs : characterSlots) {
      if (cs.character != nullptr) {
        charVsCharCollision.Remove(cs.character.GetPtr());
        cs.character->SetListener(nullptr);
        cs.character->SetCharacterVsCharacterCollision(nullptr);
        cs.character = nullptr;
      }
      if (cs.innerBodyHandle.isValid() && cs.innerBodyHandle.slot < slots.size()) {
        SlotEntry& proxy = slots[cs.innerBodyHandle.slot];
        proxy.inBroadPhase = false;
        proxy.occupied = false;
        proxy.isCharacterInnerProxy = false;
        proxy.joltId = JPH::BodyID();
      }
      cs.occupied = false;
    }
    characterSlots.clear();
    for (ShapeSlotEntry& sh : shapeSlots) {
      sh.shape = nullptr;
      sh.occupied = false;
    }
    shapeSlots.clear();
    if (physicsSystem) {
      physicsSystem->SetContactListener(nullptr);
      JPH::BodyInterface& bi = physicsSystem->GetBodyInterfaceNoLock();
      for (SlotEntry& s : slots) {
        if (!s.occupied || s.isCharacterInnerProxy || s.isRagdollPart) continue;
        if (s.inBroadPhase) {
          bi.RemoveBody(s.joltId);
          s.inBroadPhase = false;
        }
        if (!s.joltId.IsInvalid()) {
          bi.DestroyBody(s.joltId);
          s.joltId = JPH::BodyID();
        }
        s.occupied = false;
      }
    }
    physicsSystem.reset();
    jobSystem.reset();
    tempAllocator.reset();
    bitmaskGroupFilter = nullptr;
  }

  [[nodiscard]] std::uint64_t computeTopologyHash() const noexcept {
    detail::Fnv1a64 h;
    h.updateU32(kSnapshotFormatVersion);
    h.updateU32(config.maxBodies);
    h.updateU32(static_cast<std::uint32_t>(slots.size()));
    for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(slots.size()); ++i) {
      const auto& s = slots[i];
      h.updateU8(s.occupied ? 1u : 0u);
      if (!s.occupied) continue;
      h.updateU32(i);
      h.updateU32(s.generation);
      h.updateU8(static_cast<std::uint8_t>(s.motionType));
      h.updateU8(s.isTrigger ? 1u : 0u);
      h.updateU8(s.isCharacterInnerProxy ? 1u : 0u);
      h.updateU8(s.isRagdollPart ? 1u : 0u);
      h.updateU32(s.joltId.GetIndexAndSequenceNumber());
      h.updateU64(s.geometryHash);
    }
    h.updateU32(static_cast<std::uint32_t>(characterSlots.size()));
    for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(characterSlots.size()); ++i) {
      const auto& cs = characterSlots[i];
      h.updateU8(cs.occupied ? 1u : 0u);
      if (!cs.occupied) continue;
      h.updateU32(i);
      h.updateU32(cs.generation);
      h.updateU8(cs.enableInnerBody ? 1u : 0u);
      h.updateFloat(cs.radius);
      h.updateFloat(cs.height);
      h.updateFloat(cs.maxSlopeRadians);
      h.updateFloat(cs.maxStepHeight);
      h.updateFloat(cs.stickToFloorStepDown);
      h.updateU32(cs.layerBits);
      h.updateU32(cs.collisionMask);
      h.updateU32(cs.innerBodyHandle.isValid() ? cs.innerBodyHandle.slot : 0xFFFFFFFFu);
    }
    h.updateU32(static_cast<std::uint32_t>(jointSlots.size()));
    for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(jointSlots.size()); ++i) {
      const auto& js = jointSlots[i];
      h.updateU8(js.occupied ? 1u : 0u);
      if (!js.occupied) continue;
      h.updateU32(i);
      h.updateU32(js.generation);
      h.updateU32(static_cast<std::uint32_t>(js.kind));
      h.updateU64(js.bindingHash);
    }
    h.updateU32(static_cast<std::uint32_t>(ragdollSlots.size()));
    for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(ragdollSlots.size()); ++i) {
      const auto& rs = ragdollSlots[i];
      h.updateU8(rs.occupied ? 1u : 0u);
      if (!rs.occupied) continue;
      h.updateU32(i);
      h.updateU32(rs.generation);
      h.updateU32(rs.partCount);
      h.updateU64(rs.structureHash);
    }
    h.updateU32(static_cast<std::uint32_t>(vehicleSlots.size()));
    for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(vehicleSlots.size()); ++i) {
      const auto& vs = vehicleSlots[i];
      h.updateU8(vs.occupied ? 1u : 0u);
      if (!vs.occupied) continue;
      h.updateU32(i);
      h.updateU32(vs.generation);
      h.updateU32(static_cast<std::uint32_t>(vs.wheelEntities.size()));
      h.updateU64(vs.configHash);
    }
    return h.value();
  }

  [[nodiscard]] bool isOwnerThread() const noexcept { return std::this_thread::get_id() == ownerThread; }

  [[nodiscard]] bool isValidHandle(const BodyHandle& h) const noexcept {
    if (h.worldId != worldId || h.generation == 0u || h.slot >= slots.size()) return false;
    const SlotEntry& s = slots[h.slot];
    return s.occupied && !s.isCharacterInnerProxy && !s.isRagdollPart && s.generation == h.generation;
  }

  [[nodiscard]] bool isValidCharacterHandle(const CharacterHandle& h) const noexcept {
    if (h.worldId != worldId || h.generation == 0u || h.slot >= characterSlots.size()) return false;
    const CharacterSlotEntry& c = characterSlots[h.slot];
    return c.occupied && c.generation == h.generation && c.character != nullptr;
  }

  [[nodiscard]] bool isValidJointHandle(const JointHandle& h) const noexcept {
    if (h.worldId != worldId || h.generation == 0u || h.slot >= jointSlots.size()) return false;
    const JointSlotEntry& j = jointSlots[h.slot];
    return j.occupied && j.generation == h.generation && j.constraint != nullptr;
  }

  [[nodiscard]] std::uint32_t allocateJointSlotIndex() {
    if (!freeJointSlots.empty()) {
      const std::uint32_t idx = freeJointSlots.back();
      freeJointSlots.pop_back();
      return idx;
    }
    const std::uint32_t idx = static_cast<std::uint32_t>(jointSlots.size());
    jointSlots.emplace_back();
    return idx;
  }

  void wakeJointBodies(const JointSlotEntry& js) {
    if (!physicsSystem) return;
    JPH::BodyInterface& bi = physicsSystem->GetBodyInterfaceNoLock();
    if (js.bodyA.isValid() && isValidHandle(js.bodyA)) {
      const SlotEntry& sa = slots[js.bodyA.slot];
      if (sa.inBroadPhase && sa.motionType == MotionType::Dynamic) bi.ActivateBody(sa.joltId);
    }
    if (js.bodyB.isValid() && isValidHandle(js.bodyB)) {
      const SlotEntry& sb = slots[js.bodyB.slot];
      if (sb.inBroadPhase && sb.motionType == MotionType::Dynamic) bi.ActivateBody(sb.joltId);
    }
  }

  void releaseJointSlot(std::uint32_t jSlotIdx) {
    JointSlotEntry& js = jointSlots[jSlotIdx];
    if (!js.occupied) return;
    if (js.constraint != nullptr) {
      if (physicsSystem) physicsSystem->RemoveConstraint(js.constraint.GetPtr());
      js.constraint = nullptr;
    }
    if (js.activeDisabledPair) {
      contactListener.removeDisabledBodyPair(js.disabledPairKey);
      js.activeDisabledPair = false;
    }
    wakeJointBodies(js);
    js.occupied = false;
    js.broken = false;
    js.configDisablesCollision = false;
    js.bodyA = BodyHandle{};
    js.bodyB = BodyHandle{};
    js.entityA = EntityRef{};
    js.entityB = EntityRef{};
    js.disabledPairKey = 0u;
    freeJointSlots.push_back(jSlotIdx);
  }

  void detachJointsForBody(const BodyHandle& bodyHandle) {
    for (std::uint32_t jIdx = 0u; jIdx < static_cast<std::uint32_t>(jointSlots.size()); ++jIdx) {
      const JointSlotEntry& js = jointSlots[jIdx];
      if (!js.occupied) continue;
      if (js.bodyA == bodyHandle || js.bodyB == bodyHandle) {
        releaseJointSlot(jIdx);
      }
    }
  }

  [[nodiscard]] bool isValidRagdollHandle(const RagdollHandle& h) const noexcept {
    if (h.worldId != worldId || h.generation == 0u || h.slot >= ragdollSlots.size()) return false;
    const RagdollSlotEntry& r = ragdollSlots[h.slot];
    return r.occupied && r.generation == h.generation && r.ragdoll != nullptr;
  }

  [[nodiscard]] std::uint32_t allocateRagdollSlotIndex() {
    if (!freeRagdollSlots.empty()) {
      const std::uint32_t idx = freeRagdollSlots.back();
      freeRagdollSlots.pop_back();
      return idx;
    }
    const std::uint32_t idx = static_cast<std::uint32_t>(ragdollSlots.size());
    ragdollSlots.emplace_back();
    return idx;
  }

  void syncRagdollLimbSlots(const RagdollSlotEntry& rs) {
    const MotionType mt = (rs.mode == RagdollMode::Kinematic) ? MotionType::Kinematic : MotionType::Dynamic;
    for (std::uint32_t bSlot : rs.partBodySlots) {
      if (bSlot >= slots.size()) continue;
      SlotEntry& s = slots[bSlot];
      if (!s.occupied || !s.isRagdollPart) continue;
      s.inBroadPhase = rs.inPhysicsSystem;
      s.motionType = mt;
    }
  }

  void releaseRagdollSlot(std::uint32_t rSlotIdx) {
    RagdollSlotEntry& rs = ragdollSlots[rSlotIdx];
    if (!rs.occupied) return;
    if (rs.ragdoll != nullptr) {
      if (rs.inPhysicsSystem && physicsSystem) {
        rs.ragdoll->RemoveFromPhysicsSystem(/*inLockBodies=*/false);
        rs.inPhysicsSystem = false;
      }
      for (std::uint64_t pk : rs.disabledPairKeys) {
        contactListener.removeDisabledBodyPair(pk);
      }
      for (std::uint32_t bSlot : rs.partBodySlots) {
        if (bSlot >= slots.size()) continue;
        SlotEntry& s = slots[bSlot];
        if (s.occupied && s.isRagdollPart) {
          const std::uint32_t rawBid = s.joltId.GetIndexAndSequenceNumber();
          retiredBodyIds.push_back(rawBid);
          destroyedBodyIds.push_back(rawBid);
          unbindJoltIndex(s.joltId, bSlot);
          s.occupied = false;
          s.inBroadPhase = false;
          s.isRagdollPart = false;
          s.joltId = JPH::BodyID();
          s.entity = EntityRef{};
          freeSlots.push_back(bSlot);
          if (liveCount > 0u) --liveCount;
        }
      }
      rs.ragdoll = nullptr;  // ~Ragdoll destroys all Jolt limb bodies cleanly once.
    }
    rs.occupied = false;
    rs.hasPendingControl = false;
    rs.partCount = 0u;
    rs.partBodySlots.clear();
    rs.partEntities.clear();
    rs.disabledPairKeys.clear();
    rs.targetPoses.clear();
    rs.latestPoses.clear();
    freeRagdollSlots.push_back(rSlotIdx);
  }

  [[nodiscard]] bool isValidVehicleHandle(const VehicleHandle& h) const noexcept {
    if (h.worldId != worldId || h.generation == 0u || h.slot >= vehicleSlots.size()) return false;
    const VehicleSlotEntry& v = vehicleSlots[h.slot];
    return v.occupied && v.generation == h.generation && v.constraint != nullptr;
  }

  [[nodiscard]] std::uint32_t allocateVehicleSlotIndex() {
    if (!freeVehicleSlots.empty()) {
      const std::uint32_t idx = freeVehicleSlots.back();
      freeVehicleSlots.pop_back();
      return idx;
    }
    const std::uint32_t idx = static_cast<std::uint32_t>(vehicleSlots.size());
    vehicleSlots.emplace_back();
    return idx;
  }

  void releaseVehicleSlot(std::uint32_t vSlotIdx) {
    VehicleSlotEntry& vs = vehicleSlots[vSlotIdx];
    if (!vs.occupied) return;
    if (vs.constraint != nullptr) {
      if (physicsSystem) {
        physicsSystem->RemoveStepListener(vs.constraint.GetPtr());
        physicsSystem->RemoveConstraint(vs.constraint.GetPtr());
      }
      vs.constraint->SetVehicleCollisionTester(nullptr);
      vs.constraint = nullptr;
    }
    vs.collisionTester = nullptr;
    vs.wheelBodyFilter.reset();
    if (vs.chassisBody.isValid() && isValidHandle(vs.chassisBody) && physicsSystem) {
      const SlotEntry& cs = slots[vs.chassisBody.slot];
      if (cs.inBroadPhase && cs.motionType == MotionType::Dynamic) {
        physicsSystem->GetBodyInterfaceNoLock().ActivateBody(cs.joltId);
      }
    }
    vs.occupied = false;
    vs.hasPendingControl = false;
    vs.chassisBody = BodyHandle{};
    vs.chassisEntity = EntityRef{};
    vs.wheelEntities.clear();
    vs.latestWheelStates.clear();
    freeVehicleSlots.push_back(vSlotIdx);
  }

  void detachVehiclesForBody(const BodyHandle& bodyHandle) {
    for (std::uint32_t vIdx = 0u; vIdx < static_cast<std::uint32_t>(vehicleSlots.size()); ++vIdx) {
      const VehicleSlotEntry& vs = vehicleSlots[vIdx];
      if (!vs.occupied) continue;
      if (vs.chassisBody == bodyHandle) {
        releaseVehicleSlot(vIdx);
      }
    }
  }

  [[nodiscard]] std::uint32_t allocateCharacterSlotIndex() {
    if (!freeCharacterSlots.empty()) {
      const std::uint32_t idx = freeCharacterSlots.back();
      freeCharacterSlots.pop_back();
      return idx;
    }
    const std::uint32_t idx = static_cast<std::uint32_t>(characterSlots.size());
    characterSlots.emplace_back();
    return idx;
  }

  [[nodiscard]] const CharacterSlotEntry* tryResolveCharacterByJoltPtr(const JPH::CharacterVirtual* cv) const noexcept {
    if (cv == nullptr) return nullptr;
    for (const CharacterSlotEntry& cs : characterSlots) {
      if (cs.occupied && cs.character.GetPtr() == cv) return &cs;
    }
    return nullptr;
  }

  void snapshotCharacterState(CharacterSlotEntry& cs,
                              std::uint32_t slotIdx,
                              const std::array<float, 3>& actualDisp,
                              std::uint32_t extraFlags) {
    const JPH::CharacterVirtual& cv = *cs.character;
    const JPH::RVec3 pos = cv.GetPosition();
    const JPH::Quat rot = cv.GetRotation();
    const JPH::Vec3 vel = cv.GetLinearVelocity();
    const JPH::RVec3 gp = cv.GetGroundPosition();
    const JPH::Vec3 gn = cv.GetGroundNormal();
    const JPH::Vec3 gv = cv.GetGroundVelocity();

    CharacterState st{};
    st.character = CharacterHandle{worldId, slotIdx, cs.generation};
    st.entity = cs.entity;
    st.innerBody = cs.innerBodyHandle;
    st.position = {static_cast<float>(pos.GetX()), static_cast<float>(pos.GetY()), static_cast<float>(pos.GetZ())};
    st.rotation = {rot.GetX(), rot.GetY(), rot.GetZ(), rot.GetW()};
    st.linearVelocity = {vel.GetX(), vel.GetY(), vel.GetZ()};
    st.actualDisplacement = actualDisp;
    st.groundPosition = {static_cast<float>(gp.GetX()), static_cast<float>(gp.GetY()), static_cast<float>(gp.GetZ())};
    st.groundNormal = cv.IsSupported() ? std::array<float, 3>{gn.GetX(), gn.GetY(), gn.GetZ()}
                                       : std::array<float, 3>{0.0f, 1.0f, 0.0f};
    st.groundVelocity = {gv.GetX(), gv.GetY(), gv.GetZ()};
    st.groundState = detail::toAtlantisGroundState(cv.GetGroundState());

    const JPH::BodyID gbid = cv.GetGroundBodyID();
    if (!gbid.IsInvalid()) {
      std::uint32_t gSlot = 0u;
      if (const SlotEntry* gs = tryResolveJoltBody(gbid, &gSlot)) {
        st.groundBody = BodyHandle{worldId, gSlot, gs->generation};
        st.groundEntity = gs->entity;
      }
    }

    std::uint32_t flags = extraFlags;
    if (cv.GetMaxHitsExceeded()) flags |= toMask(CharacterStateFlags::MaxHitsExceeded);
    for (const JPH::CharacterContact& c : cv.GetActiveContacts()) {
      if (!c.mHadCollision || c.mWasDiscarded || c.mIsSensorB) continue;
      if (c.mSurfaceNormal.GetY() <= -0.5f) {
        flags |= toMask(CharacterStateFlags::HitCeiling);
      } else if (cv.IsSlopeTooSteep(c.mSurfaceNormal)) {
        flags |= toMask(CharacterStateFlags::HitWall);
      }
    }
    st.flags = flags;
    cs.latestState = st;
  }

  [[nodiscard]] bool isValidShapeHandle(const ShapeHandle& h) const noexcept {
    if (h.worldId != worldId || h.generation == 0u || h.slot >= shapeSlots.size()) return false;
    const ShapeSlotEntry& s = shapeSlots[h.slot];
    return s.occupied && s.generation == h.generation && s.shape != nullptr;
  }

  [[nodiscard]] std::uint32_t allocateShapeSlotIndex() {
    if (!freeShapeSlots.empty()) {
      const std::uint32_t idx = freeShapeSlots.back();
      freeShapeSlots.pop_back();
      return idx;
    }
    const std::uint32_t idx = static_cast<std::uint32_t>(shapeSlots.size());
    shapeSlots.emplace_back();
    return idx;
  }

  [[nodiscard]] const SlotEntry* tryResolveJoltBody(const JPH::BodyID& id, std::uint32_t* outSlot = nullptr) const noexcept {
    if (id.IsInvalid()) return nullptr;
    const std::uint32_t idx = id.GetIndex();
    if (idx >= joltIndexToSlot.size()) return nullptr;
    const std::int32_t slotIdx = joltIndexToSlot[idx];
    if (slotIdx < 0 || static_cast<std::size_t>(slotIdx) >= slots.size()) return nullptr;
    const SlotEntry& s = slots[static_cast<std::size_t>(slotIdx)];
    if (!s.occupied || s.joltId != id) return nullptr;
    if (outSlot != nullptr) *outSlot = static_cast<std::uint32_t>(slotIdx);
    return &s;
  }

  void bindJoltIndex(const JPH::BodyID& id, std::uint32_t slotIdx) {
    const std::uint32_t idx = id.GetIndex();
    if (idx >= joltIndexToSlot.size()) joltIndexToSlot.resize(static_cast<std::size_t>(idx) + 1u, -1);
    joltIndexToSlot[idx] = static_cast<std::int32_t>(slotIdx);
  }

  void unbindJoltIndex(const JPH::BodyID& id, std::uint32_t slotIdx) noexcept {
    const std::uint32_t idx = id.GetIndex();
    if (idx < joltIndexToSlot.size() && joltIndexToSlot[idx] == static_cast<std::int32_t>(slotIdx)) {
      joltIndexToSlot[idx] = -1;
    }
  }

  [[nodiscard]] std::uint32_t allocateSlotIndex() {
    if (!freeSlots.empty()) {
      const std::uint32_t idx = freeSlots.back();
      freeSlots.pop_back();
      return idx;
    }
    const std::uint32_t idx = static_cast<std::uint32_t>(slots.size());
    slots.emplace_back();
    return idx;
  }
#endif
};

bool isPhysicsBackendAvailable() noexcept {
#if ATLANTIS_PHYSICS_HAS_JOLT
  return true;
#else
  return false;
#endif
}

PhysicsWorld::PhysicsWorld(std::unique_ptr<Impl> impl) noexcept : impl_(std::move(impl)) {}

PhysicsWorld::~PhysicsWorld() = default;
PhysicsWorld::PhysicsWorld(PhysicsWorld&&) noexcept = default;
PhysicsWorld& PhysicsWorld::operator=(PhysicsWorld&&) noexcept = default;

Result<std::unique_ptr<PhysicsWorld>, PhysicsError> PhysicsWorld::create(const PhysicsWorldConfig& config) {
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)config;
  return Result<std::unique_ptr<PhysicsWorld>, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable,
                   "Jolt Physics backend is disabled (ATLANTIS_ENABLE_PHYSICS_JOLT=OFF)."});
#else
  if (!isFinite3(config.gravity)) {
    return Result<std::unique_ptr<PhysicsWorld>, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::InvalidArgument, "PhysicsWorldConfig.gravity must be finite."});
  }
  if (config.maxBodies == 0u || config.maxBodies > 65536u) {
    return Result<std::unique_ptr<PhysicsWorld>, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::InvalidArgument, "PhysicsWorldConfig.maxBodies must be in [1, 65536]."});
  }
  if (config.maxBodyPairs == 0u || config.maxContactConstraints == 0u) {
    return Result<std::unique_ptr<PhysicsWorld>, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::InvalidArgument,
                     "PhysicsWorldConfig maxBodyPairs and maxContactConstraints must be > 0."});
  }
  if (config.tempAllocatorBytes < 64u * 1024u) {
    return Result<std::unique_ptr<PhysicsWorld>, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::InvalidArgument,
                     "PhysicsWorldConfig.tempAllocatorBytes must be >= 65536 bytes."});
  }
  std::uint32_t resolvedWorkers = 0u;
  if (!detail::resolveWorkerThreadCount(config.workerThreadCount, kMaxPhysicsWorkerThreads, resolvedWorkers)) {
    return Result<std::unique_ptr<PhysicsWorld>, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::InvalidArgument,
                     "PhysicsWorldConfig.workerThreadCount must be in [0, 16] or kAutoPhysicsWorkerThreads."});
  }

  try {
    auto impl = std::make_unique<Impl>();
    impl->runtimeLease = detail::acquireJoltRuntimeLease();
    impl->worldId = g_nextWorldId.fetch_add(1u, std::memory_order_relaxed);
    if (impl->worldId == 0u) impl->worldId = g_nextWorldId.fetch_add(1u, std::memory_order_relaxed);
    impl->ownerThread = std::this_thread::get_id();
    impl->config = config;
    impl->resolvedWorkerThreads = resolvedWorkers;

    impl->bitmaskGroupFilter = new BitmaskGroupFilter();
    impl->tempAllocator = std::make_unique<JPH::TempAllocatorImplWithMallocFallback>(config.tempAllocatorBytes);
    if (resolvedWorkers == 0u) {
      impl->jobSystem = std::make_unique<JPH::JobSystemSingleThreaded>(JPH::cMaxPhysicsJobs);
    } else {
      impl->jobSystem = std::make_unique<JPH::JobSystemThreadPool>(
          JPH::cMaxPhysicsJobs, JPH::cMaxPhysicsBarriers, static_cast<int>(resolvedWorkers));
    }
    impl->physicsSystem = std::make_unique<JPH::PhysicsSystem>();
    impl->physicsSystem->Init(config.maxBodies, /*inNumBodyMutexes=*/0u, config.maxBodyPairs,
                              config.maxContactConstraints, impl->bpLayerInterface, impl->objVsBpFilter,
                              impl->objLayerPairFilter);
    impl->physicsSystem->SetContactListener(&impl->contactListener);
    // Tighten penetration slop from Jolt's 2cm default to 5mm so 1m resting bodies do not visibly sink into floors.
    JPH::PhysicsSettings physSettings = impl->physicsSystem->GetPhysicsSettings();
    physSettings.mPenetrationSlop = 0.005f;
    impl->physicsSystem->SetPhysicsSettings(physSettings);
    impl->physicsSystem->SetGravity(JPH::Vec3(config.gravity[0], config.gravity[1], config.gravity[2]));

    const std::size_t initialCap = std::min<std::uint32_t>(config.maxBodies, 256u);
    impl->slots.reserve(initialCap);
    impl->joltIndexToSlot.assign(initialCap, -1);
    impl->lastChanges.reserve(initialCap);
    impl->lastEvents.reserve(64u);
    return Result<std::unique_ptr<PhysicsWorld>, PhysicsError>::Ok(
        std::unique_ptr<PhysicsWorld>(new PhysicsWorld(std::move(impl))));
  } catch (const std::exception& ex) {
    return Result<std::unique_ptr<PhysicsWorld>, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::SimulationError, std::string("PhysicsWorld::create failed: ") + ex.what()});
  }
#endif
}

std::uint32_t PhysicsWorld::worldId() const noexcept { return impl_ ? impl_->worldId : 0u; }

const PhysicsWorldConfig& PhysicsWorld::config() const noexcept { return impl_->config; }

Result<std::uint32_t, PhysicsError> PhysicsWorld::applyCommands(
    std::span<const PhysicsCommand> commands,
    std::span<BodyHandle> outHandles,
    std::uint32_t* outFailedIndex) {
  if (outFailedIndex != nullptr) *outFailedIndex = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)commands;
  (void)outHandles;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  impl_->scratchV1Convert.resize(commands.size());
  for (std::size_t i = 0; i < commands.size(); ++i) {
    const PhysicsCommand& src = commands[i];
    PhysicsCommandV2 dst{};
    dst.kind = (src.kind == PhysicsCommandKind::CreateBoxBody) ? PhysicsCommandKind::CreateBody : src.kind;
    // Reject P1-only command kinds accidentally routed through the frozen v1.34 command struct.
    if (src.kind != PhysicsCommandKind::CreateBoxBody && src.kind != PhysicsCommandKind::DestroyBody &&
        src.kind != PhysicsCommandKind::SetBodyEnabled && src.kind != PhysicsCommandKind::AddImpulse &&
        src.kind != PhysicsCommandKind::Teleport) {
      if (outFailedIndex != nullptr) *outFailedIndex = static_cast<std::uint32_t>(i);
      return Result<std::uint32_t, PhysicsError>::Err(
          PhysicsError{PhysicsErrorCode::InvalidArgument, "Unknown PhysicsCommandKind in V1 command batch."});
    }
    if (src.kind == PhysicsCommandKind::CreateBoxBody &&
        src.motionType != MotionType::Static && src.motionType != MotionType::Dynamic) {
      if (outFailedIndex != nullptr) *outFailedIndex = static_cast<std::uint32_t>(i);
      return Result<std::uint32_t, PhysicsError>::Err(
          PhysicsError{PhysicsErrorCode::InvalidArgument, "Invalid motionType in CreateBoxBody."});
    }
    dst.handle = src.handle;
    dst.entity = src.entity;
    dst.motionType = src.motionType;
    dst.shapeKind = ShapeKind::Box;
    dst.motionQuality = MotionQuality::Discrete;
    dst.allowSleep = src.allowSleep;
    dst.enabled = src.enabled;
    dst.clearVelocity = src.clearVelocity;
    dst.isTrigger = false;
    dst.layerBits = 1u;
    dst.collisionMask = 0xFFFFFFFFu;
    dst.tagId = 0u;
    dst.colliderId = 0u;
    dst.mass = src.mass;
    dst.gravityFactor = 1.0f;
    dst.friction = src.friction;
    dst.restitution = src.restitution;
    dst.linearDamping = src.linearDamping;
    dst.angularDamping = src.angularDamping;
    dst.position = src.position;
    dst.rotation = src.rotation;
    dst.shapeParams = src.halfExtents;
    dst.scale = src.scale;
    dst.linearVelocity = src.linearVelocity;
    dst.angularVelocity = src.angularVelocity;
    dst.vectorParam = src.impulse;
    impl_->scratchV1Convert[i] = dst;
  }
  return applyCommandsV2(impl_->scratchV1Convert, outHandles, outFailedIndex);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::applyCommandsV2(
    std::span<const PhysicsCommandV2> commands,
    std::span<BodyHandle> outHandles,
    std::uint32_t* outFailedIndex) {
  if (outFailedIndex != nullptr) *outFailedIndex = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)commands;
  (void)outHandles;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  impl_->scratchV2Convert.resize(commands.size());
  for (std::size_t i = 0; i < commands.size(); ++i) {
    const PhysicsCommandV2& src = commands[i];
    if (src.kind == PhysicsCommandKind::CreateBoxBody || src.kind == PhysicsCommandKind::CreateBody) {
      const ShapeKind sk = (src.kind == PhysicsCommandKind::CreateBoxBody) ? ShapeKind::Box : src.shapeKind;
      if (sk != ShapeKind::Box && sk != ShapeKind::Sphere && sk != ShapeKind::Capsule) {
        if (outFailedIndex != nullptr) *outFailedIndex = static_cast<std::uint32_t>(i);
        return Result<std::uint32_t, PhysicsError>::Err(
            PhysicsError{PhysicsErrorCode::InvalidArgument, "Invalid shapeKind in V2 CreateBody."});
      }
      if (!isUnitScale(src.scale)) {
        if (outFailedIndex != nullptr) *outFailedIndex = static_cast<std::uint32_t>(i);
        return Result<std::uint32_t, PhysicsError>::Err(PhysicsError{
            PhysicsErrorCode::InvalidArgument,
            "P0/P1 CreateBody requires unit scale (1, 1, 1); non-unit scale requires applyCommandsV3."});
      }
    }
    PhysicsCommandV3 dst{};
    dst.kind = src.kind;
    dst.handle = src.handle;
    dst.entity = src.entity;
    dst.motionType = src.motionType;
    dst.shapeKind = src.shapeKind;
    dst.motionQuality = src.motionQuality;
    dst.allowSleep = src.allowSleep;
    dst.enabled = src.enabled;
    dst.clearVelocity = src.clearVelocity;
    dst.isTrigger = src.isTrigger;
    dst.setLinearVelocity = src.setLinearVelocity;
    dst.setAngularVelocity = src.setAngularVelocity;
    dst.layerBits = src.layerBits;
    dst.collisionMask = src.collisionMask;
    dst.tagId = src.tagId;
    dst.colliderId = src.colliderId;
    dst.mass = src.mass;
    dst.gravityFactor = src.gravityFactor;
    dst.friction = src.friction;
    dst.restitution = src.restitution;
    dst.linearDamping = src.linearDamping;
    dst.angularDamping = src.angularDamping;
    dst.position = src.position;
    dst.rotation = src.rotation;
    dst.localCenter = {0.0f, 0.0f, 0.0f};
    dst.shapeParams = src.shapeParams;
    dst.scale = src.scale;
    dst.linearVelocity = src.linearVelocity;
    dst.angularVelocity = src.angularVelocity;
    dst.vectorParam = src.vectorParam;
    impl_->scratchV2Convert[i] = dst;
  }
  return applyCommandsV3(impl_->scratchV2Convert, outHandles, outFailedIndex);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::applyCommandsV3(
    std::span<const PhysicsCommandV3> commands,
    std::span<BodyHandle> outHandles,
    std::uint32_t* outFailedIndex) {
  if (outFailedIndex != nullptr) *outFailedIndex = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)commands;
  (void)outHandles;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld::applyCommandsV3 must be called on the owner thread."});
  }
  if (!outHandles.empty() && outHandles.size() != commands.size()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::InvalidArgument, "outHandles size must be 0 or equal to commands.size()."});
  }
  if (commands.empty()) return Result<std::uint32_t, PhysicsError>::Ok(0u);

  auto failAt = [&](std::uint32_t idx, PhysicsErrorCode code, std::string msg) {
    if (outFailedIndex != nullptr) *outFailedIndex = idx;
    return Result<std::uint32_t, PhysicsError>::Err(PhysicsError{code, std::move(msg)});
  };

  // Phase 1: Full atomic pre-validation before any Jolt mutation (Specs 0344/0348/0350).
  const std::size_t existingSlots = impl_->slots.size();
  impl_->scratchDestroyed.assign(existingSlots, 0u);
  impl_->scratchEnabled.resize(existingSlots);
  for (std::size_t s = 0; s < existingSlots; ++s) {
    impl_->scratchEnabled[s] = impl_->slots[s].inBroadPhase ? 1u : 0u;
  }
  std::uint32_t projectedLive = impl_->liveCount;

  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(commands.size()); ++i) {
    const PhysicsCommandV3& cmd = commands[i];
    switch (cmd.kind) {
      case PhysicsCommandKind::CreateBoxBody:
      case PhysicsCommandKind::CreateBody: {
        if (cmd.motionType != MotionType::Static && cmd.motionType != MotionType::Dynamic &&
            cmd.motionType != MotionType::Kinematic) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "Invalid motionType in CreateBody.");
        }
        const ShapeKind shapeKind = (cmd.kind == PhysicsCommandKind::CreateBoxBody) ? ShapeKind::Box : cmd.shapeKind;
        const bool isComplex = isComplexShapeKind(shapeKind);
        if (!isComplex && shapeKind != ShapeKind::Box && shapeKind != ShapeKind::Sphere &&
            shapeKind != ShapeKind::Capsule) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "Invalid shapeKind in CreateBody.");
        }
        if (cmd.motionQuality != MotionQuality::Discrete && cmd.motionQuality != MotionQuality::LinearCast) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "Invalid motionQuality in CreateBody.");
        }
        if (cmd.motionQuality == MotionQuality::LinearCast && cmd.motionType != MotionType::Dynamic) {
          return failAt(i, PhysicsErrorCode::Refused, "MotionQuality::LinearCast CCD is only valid on Dynamic bodies.");
        }
        if (cmd.layerBits == 0u) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "CreateBody layerBits must be non-zero.");
        }
        if (!isFinite3(cmd.position) || !isFinite3(cmd.localCenter) || !isFinite3(cmd.linearVelocity) ||
            !isFinite3(cmd.angularVelocity)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "Non-finite vector in CreateBody.");
        }
        if (!detail::isValidPositiveScaleForShape(shapeKind, cmd.scale)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument,
                        "CreateBody scale must be finite, positive, and uniform for Sphere/Capsule.");
        }
        if (isComplex) {
          if (!impl_->isValidShapeHandle(cmd.shapeHandle)) {
            return failAt(i, PhysicsErrorCode::NotFound, "CreateBody complex ShapeHandle is invalid or destroyed.");
          }
          const Impl::ShapeSlotEntry& sh = impl_->shapeSlots[cmd.shapeHandle.slot];
          if (sh.kind != shapeKind) {
            return failAt(i, PhysicsErrorCode::InvalidArgument,
                          "CreateBody ShapeHandle kind does not match command shapeKind.");
          }
          if (cmd.motionType != MotionType::Static && !sh.isDynamicCompatible) {
            return failAt(i, PhysicsErrorCode::Refused,
                          "Concave/HeightField shapes are Static-only and cannot be attached to Dynamic/Kinematic bodies.");
          }
          if (!isUnitScale(cmd.scale) &&
              !sh.shape->IsValidScale(JPH::Vec3(cmd.scale[0], cmd.scale[1], cmd.scale[2]))) {
            return failAt(i, PhysicsErrorCode::InvalidArgument,
                          "CreateBody scale is not supported by the referenced cooked shape.");
          }
        } else if (!isValidShapeParams(shapeKind, cmd.shapeParams)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "CreateBody shape dimensions must be finite and > 0.");
        }
        std::array<float, 4> normQ{};
        if (!tryNormalizeQuat(cmd.rotation, normQ)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "CreateBody rotation quaternion is invalid.");
        }
        if (!std::isfinite(cmd.friction) || cmd.friction < 0.0f || !std::isfinite(cmd.restitution) ||
            cmd.restitution < 0.0f || !std::isfinite(cmd.linearDamping) || cmd.linearDamping < 0.0f ||
            !std::isfinite(cmd.angularDamping) || cmd.angularDamping < 0.0f || !std::isfinite(cmd.gravityFactor)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument,
                        "CreateBody material/damping/gravityFactor values must be finite and non-negative where required.");
        }
        if (cmd.motionType == MotionType::Dynamic && (!std::isfinite(cmd.mass) || !(cmd.mass > 0.0f))) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "Dynamic CreateBody mass must be finite and > 0.");
        }
        if (projectedLive >= impl_->config.maxBodies) {
          return failAt(i, PhysicsErrorCode::CapacityExceeded, "PhysicsWorld maxBodies capacity exceeded.");
        }
        ++projectedLive;
        break;
      }

      case PhysicsCommandKind::DestroyBody: {
        if (!impl_->isValidHandle(cmd.handle)) {
          return failAt(i, PhysicsErrorCode::NotFound, "DestroyBody target handle is invalid or stale.");
        }
        if (impl_->scratchDestroyed[cmd.handle.slot] != 0u) {
          return failAt(i, PhysicsErrorCode::NotFound, "DestroyBody duplicate destruction of handle in batch.");
        }
        impl_->scratchDestroyed[cmd.handle.slot] = 1u;
        --projectedLive;
        break;
      }

      case PhysicsCommandKind::SetBodyEnabled: {
        if (!impl_->isValidHandle(cmd.handle) || impl_->scratchDestroyed[cmd.handle.slot] != 0u) {
          return failAt(i, PhysicsErrorCode::NotFound, "SetBodyEnabled target handle is invalid or destroyed.");
        }
        impl_->scratchEnabled[cmd.handle.slot] = cmd.enabled ? 1u : 0u;
        break;
      }

      case PhysicsCommandKind::AddImpulse: {
        if (!impl_->isValidHandle(cmd.handle) || impl_->scratchDestroyed[cmd.handle.slot] != 0u) {
          return failAt(i, PhysicsErrorCode::NotFound, "AddImpulse target handle is invalid or destroyed.");
        }
        if (impl_->slots[cmd.handle.slot].motionType != MotionType::Dynamic) {
          return failAt(i, PhysicsErrorCode::Refused, "AddImpulse is only valid on Dynamic bodies.");
        }
        if (impl_->scratchEnabled[cmd.handle.slot] == 0u) {
          return failAt(i, PhysicsErrorCode::Refused, "AddImpulse requires an enabled Dynamic body.");
        }
        if (!isFinite3(cmd.vectorParam)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "AddImpulse vector must be finite.");
        }
        break;
      }

      case PhysicsCommandKind::AddForce: {
        if (!impl_->isValidHandle(cmd.handle) || impl_->scratchDestroyed[cmd.handle.slot] != 0u) {
          return failAt(i, PhysicsErrorCode::NotFound, "AddForce target handle is invalid or destroyed.");
        }
        if (impl_->slots[cmd.handle.slot].motionType != MotionType::Dynamic) {
          return failAt(i, PhysicsErrorCode::Refused, "AddForce is only valid on Dynamic bodies.");
        }
        if (impl_->scratchEnabled[cmd.handle.slot] == 0u) {
          return failAt(i, PhysicsErrorCode::Refused, "AddForce requires an enabled Dynamic body.");
        }
        if (!isFinite3(cmd.vectorParam)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "AddForce vector must be finite.");
        }
        break;
      }

      case PhysicsCommandKind::SetVelocity: {
        if (!impl_->isValidHandle(cmd.handle) || impl_->scratchDestroyed[cmd.handle.slot] != 0u) {
          return failAt(i, PhysicsErrorCode::NotFound, "SetVelocity target handle is invalid or destroyed.");
        }
        const MotionType mt = impl_->slots[cmd.handle.slot].motionType;
        if (mt != MotionType::Dynamic && mt != MotionType::Kinematic) {
          return failAt(i, PhysicsErrorCode::Refused, "SetVelocity is only valid on Dynamic or Kinematic bodies.");
        }
        if (impl_->scratchEnabled[cmd.handle.slot] == 0u) {
          return failAt(i, PhysicsErrorCode::Refused, "SetVelocity requires an enabled body.");
        }
        if (!cmd.setLinearVelocity && !cmd.setAngularVelocity) {
          return failAt(i, PhysicsErrorCode::InvalidArgument,
                        "SetVelocity requires setLinearVelocity and/or setAngularVelocity.");
        }
        if ((cmd.setLinearVelocity && !isFinite3(cmd.linearVelocity)) ||
            (cmd.setAngularVelocity && !isFinite3(cmd.angularVelocity))) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "SetVelocity vectors must be finite.");
        }
        break;
      }

      case PhysicsCommandKind::MoveKinematic: {
        if (!impl_->isValidHandle(cmd.handle) || impl_->scratchDestroyed[cmd.handle.slot] != 0u) {
          return failAt(i, PhysicsErrorCode::NotFound, "MoveKinematic target handle is invalid or destroyed.");
        }
        if (impl_->slots[cmd.handle.slot].motionType != MotionType::Kinematic) {
          return failAt(i, PhysicsErrorCode::Refused, "MoveKinematic is only valid on Kinematic bodies.");
        }
        if (impl_->scratchEnabled[cmd.handle.slot] == 0u) {
          return failAt(i, PhysicsErrorCode::Refused, "MoveKinematic requires an enabled Kinematic body.");
        }
        if (!isFinite3(cmd.position)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "MoveKinematic target position must be finite.");
        }
        std::array<float, 4> normQ{};
        if (!tryNormalizeQuat(cmd.rotation, normQ)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "MoveKinematic target rotation quaternion is invalid.");
        }
        break;
      }

      case PhysicsCommandKind::Teleport: {
        if (!impl_->isValidHandle(cmd.handle) || impl_->scratchDestroyed[cmd.handle.slot] != 0u) {
          return failAt(i, PhysicsErrorCode::NotFound, "Teleport target handle is invalid or destroyed.");
        }
        if (!isFinite3(cmd.position)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "Teleport position must be finite.");
        }
        std::array<float, 4> normQ{};
        if (!tryNormalizeQuat(cmd.rotation, normQ)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "Teleport rotation quaternion is invalid.");
        }
        break;
      }

      default:
        return failAt(i, PhysicsErrorCode::InvalidArgument, "Unknown PhysicsCommandKind.");
    }
  }

  // Phase 2: Execute validated batch against Jolt.
  JPH::BodyInterface& bi = impl_->physicsSystem->GetBodyInterfaceNoLock();
  if (!outHandles.empty()) {
    std::fill(outHandles.begin(), outHandles.end(), BodyHandle{});
  }

  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(commands.size()); ++i) {
    const PhysicsCommandV3& cmd = commands[i];
    switch (cmd.kind) {
      case PhysicsCommandKind::CreateBoxBody:
      case PhysicsCommandKind::CreateBody: {
        std::array<float, 4> q{};
        (void)tryNormalizeQuat(cmd.rotation, q);
        const ShapeKind shapeKind = (cmd.kind == PhysicsCommandKind::CreateBoxBody) ? ShapeKind::Box : cmd.shapeKind;
        JPH::ShapeRefC baseShape;
        if (isComplexShapeKind(shapeKind)) {
          baseShape = impl_->shapeSlots[cmd.shapeHandle.slot].shape;
        } else {
          const JPH::ShapeSettings::ShapeResult shapeResult = createJoltShape(shapeKind, cmd.shapeParams);
          if (shapeResult.HasError()) {
            return failAt(i, PhysicsErrorCode::SimulationError,
                          std::string("Jolt shape creation failed: ") + shapeResult.GetError().c_str());
          }
          baseShape = shapeResult.Get();
        }
        auto wrappedRes =
            detail::wrapShapeWithScaleAndLocalCenter(baseShape.GetPtr(), shapeKind, cmd.localCenter, cmd.scale);
        if (wrappedRes.isErr()) {
          return failAt(i, wrappedRes.error().code, wrappedRes.error().message);
        }

        const bool isDynamic = (cmd.motionType == MotionType::Dynamic);
        const bool isKinematic = (cmd.motionType == MotionType::Kinematic);
        const JPH::EMotionType joltMotion = isDynamic ? JPH::EMotionType::Dynamic
                                                      : (isKinematic ? JPH::EMotionType::Kinematic
                                                                     : JPH::EMotionType::Static);
        const JPH::ObjectLayer joltLayer =
            (isDynamic || isKinematic) ? layers::kMoving
                                       : (cmd.isTrigger ? layers::kStaticSensor : layers::kStaticSolid);

        JPH::BodyCreationSettings settings(wrappedRes.value(),
                                           JPH::RVec3(cmd.position[0], cmd.position[1], cmd.position[2]),
                                           JPH::Quat(q[0], q[1], q[2], q[3]), joltMotion, joltLayer);
        settings.mIsSensor = cmd.isTrigger;
        settings.mFriction = cmd.friction;
        settings.mRestitution = cmd.restitution;
        settings.mLinearDamping = cmd.linearDamping;
        settings.mAngularDamping = cmd.angularDamping;
        settings.mGravityFactor = cmd.gravityFactor;
        settings.mAllowSleeping = cmd.allowSleep;
        settings.mMotionQuality = (cmd.motionQuality == MotionQuality::LinearCast) ? JPH::EMotionQuality::LinearCast
                                                                                   : JPH::EMotionQuality::Discrete;
        settings.mCollisionGroup =
            JPH::CollisionGroup(impl_->bitmaskGroupFilter.GetPtr(), cmd.layerBits, cmd.collisionMask);
        // Allow kinematic bodies to generate contact events against static bodies when needed.
        if (isKinematic) settings.mCollideKinematicVsNonDynamic = true;

        if (isDynamic) {
          settings.mOverrideMassProperties = JPH::EOverrideMassProperties::CalculateInertia;
          settings.mMassPropertiesOverride.mMass = cmd.mass;
          settings.mLinearVelocity =
              JPH::Vec3(cmd.linearVelocity[0], cmd.linearVelocity[1], cmd.linearVelocity[2]);
          settings.mAngularVelocity =
              JPH::Vec3(cmd.angularVelocity[0], cmd.angularVelocity[1], cmd.angularVelocity[2]);
        } else if (isKinematic) {
          settings.mLinearVelocity =
              JPH::Vec3(cmd.linearVelocity[0], cmd.linearVelocity[1], cmd.linearVelocity[2]);
          settings.mAngularVelocity =
              JPH::Vec3(cmd.angularVelocity[0], cmd.angularVelocity[1], cmd.angularVelocity[2]);
        }

        JPH::Body* body = bi.CreateBody(settings);
        if (body == nullptr) {
          return failAt(i, PhysicsErrorCode::CapacityExceeded, "Jolt BodyInterface::CreateBody returned null.");
        }

        const std::uint32_t slotIdx = impl_->allocateSlotIndex();
        Impl::SlotEntry& slot = impl_->slots[slotIdx];
        slot.generation = (slot.generation == 0u || slot.generation == 0xFFFFFFFFu) ? 1u : (slot.generation + 1u);
        slot.occupied = true;
        slot.inBroadPhase = false;
        slot.isTrigger = cmd.isTrigger;
        slot.motionType = cmd.motionType;
        slot.layerBits = cmd.layerBits;
        slot.collisionMask = cmd.collisionMask;
        slot.tagId = cmd.tagId;
        slot.colliderId = cmd.colliderId;
        {
          detail::Fnv1a64 gh;
          gh.updateU8(static_cast<std::uint8_t>(shapeKind));
          if (isComplexShapeKind(shapeKind)) {
            gh.updateU64(impl_->shapeSlots[cmd.shapeHandle.slot].geometryHash);
          } else {
            gh.updateFloat3(cmd.shapeParams);
          }
          gh.updateFloat3(cmd.localCenter);
          gh.updateFloat3(cmd.scale);
          gh.updateU32(cmd.layerBits);
          gh.updateU32(cmd.collisionMask);
          gh.updateU8(static_cast<std::uint8_t>(cmd.motionQuality));
          gh.updateFloat(isDynamic ? cmd.mass : 0.0f);
          gh.updateFloat(cmd.friction);
          gh.updateFloat(cmd.restitution);
          gh.updateFloat(cmd.linearDamping);
          gh.updateFloat(cmd.angularDamping);
          gh.updateFloat(cmd.gravityFactor);
          slot.geometryHash = gh.value();
        }
        slot.entity = cmd.entity;
        slot.joltId = body->GetID();
        slot.teleportedSinceLastStep = false;
        slot.forceEmitNextStep = isDynamic || isKinematic;
        slot.hasPendingKinematicTarget = false;
        slot.pendingForce = {0.0f, 0.0f, 0.0f};

        const BodyHandle minted{impl_->worldId, slotIdx, slot.generation};
        impl_->bindJoltIndex(slot.joltId, slotIdx);
        impl_->bodyIdIdentityMap[slot.joltId.GetIndexAndSequenceNumber()] =
            detail::CachedBodyIdentity{minted, slot.entity, slot.tagId, slot.colliderId, slot.isTrigger};

        if (cmd.enabled) {
          const bool shouldActivate = isDynamic || isKinematic;
          bi.AddBody(slot.joltId, shouldActivate ? JPH::EActivation::Activate : JPH::EActivation::DontActivate);
          slot.inBroadPhase = true;
          slot.wasActiveLastStep = shouldActivate;
        } else {
          slot.wasActiveLastStep = false;
        }

        ++impl_->liveCount;
        if (!outHandles.empty()) outHandles[i] = minted;
        break;
      }

      case PhysicsCommandKind::DestroyBody: {
        // Auto-detach any VehicleConstraints and TwoBodyConstraints referencing this body BEFORE Jolt destroys it (ADR 0390 D1 / ADR 0393 D2).
        impl_->detachVehiclesForBody(cmd.handle);
        impl_->detachJointsForBody(cmd.handle);
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        const std::uint32_t rawBid = slot.joltId.GetIndexAndSequenceNumber();
        impl_->retiredBodyIds.push_back(rawBid);
        impl_->destroyedBodyIds.push_back(rawBid);
        impl_->unbindJoltIndex(slot.joltId, cmd.handle.slot);
        if (slot.inBroadPhase) {
          bi.RemoveBody(slot.joltId);
          slot.inBroadPhase = false;
        }
        bi.DestroyBody(slot.joltId);
        slot.joltId = JPH::BodyID();
        slot.occupied = false;
        slot.isTrigger = false;
        slot.wasActiveLastStep = false;
        slot.teleportedSinceLastStep = false;
        slot.forceEmitNextStep = false;
        slot.hasPendingKinematicTarget = false;
        slot.pendingForce = {0.0f, 0.0f, 0.0f};
        slot.entity = EntityRef{};
        impl_->freeSlots.push_back(cmd.handle.slot);
        --impl_->liveCount;
        break;
      }

      case PhysicsCommandKind::SetBodyEnabled: {
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        const bool isMoving = (slot.motionType == MotionType::Dynamic || slot.motionType == MotionType::Kinematic);
        if (cmd.enabled && !slot.inBroadPhase) {
          bi.AddBody(slot.joltId, isMoving ? JPH::EActivation::Activate : JPH::EActivation::DontActivate);
          slot.inBroadPhase = true;
          slot.wasActiveLastStep = isMoving;
          if (isMoving) slot.forceEmitNextStep = true;
        } else if (!cmd.enabled && slot.inBroadPhase) {
          impl_->retiredBodyIds.push_back(slot.joltId.GetIndexAndSequenceNumber());
          bi.RemoveBody(slot.joltId);
          slot.inBroadPhase = false;
          slot.wasActiveLastStep = false;
          slot.hasPendingKinematicTarget = false;
          slot.pendingForce = {0.0f, 0.0f, 0.0f};
        }
        if (!outHandles.empty()) outHandles[i] = cmd.handle;
        break;
      }

      case PhysicsCommandKind::AddImpulse: {
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        bi.AddImpulse(slot.joltId, JPH::Vec3(cmd.vectorParam[0], cmd.vectorParam[1], cmd.vectorParam[2]));
        if (slot.inBroadPhase) slot.wasActiveLastStep = true;
        slot.forceEmitNextStep = true;
        if (!outHandles.empty()) outHandles[i] = cmd.handle;
        break;
      }

      case PhysicsCommandKind::AddForce: {
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        slot.pendingForce[0] += cmd.vectorParam[0];
        slot.pendingForce[1] += cmd.vectorParam[1];
        slot.pendingForce[2] += cmd.vectorParam[2];
        if (slot.inBroadPhase) slot.wasActiveLastStep = true;
        slot.forceEmitNextStep = true;
        if (!outHandles.empty()) outHandles[i] = cmd.handle;
        break;
      }

      case PhysicsCommandKind::SetVelocity: {
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        if (cmd.setLinearVelocity && cmd.setAngularVelocity) {
          bi.SetLinearAndAngularVelocity(
              slot.joltId, JPH::Vec3(cmd.linearVelocity[0], cmd.linearVelocity[1], cmd.linearVelocity[2]),
              JPH::Vec3(cmd.angularVelocity[0], cmd.angularVelocity[1], cmd.angularVelocity[2]));
        } else if (cmd.setLinearVelocity) {
          bi.SetLinearVelocity(slot.joltId,
                               JPH::Vec3(cmd.linearVelocity[0], cmd.linearVelocity[1], cmd.linearVelocity[2]));
        } else if (cmd.setAngularVelocity) {
          bi.SetAngularVelocity(slot.joltId,
                                JPH::Vec3(cmd.angularVelocity[0], cmd.angularVelocity[1], cmd.angularVelocity[2]));
        }
        if (slot.inBroadPhase) {
          bi.ActivateBody(slot.joltId);
          slot.wasActiveLastStep = true;
        }
        slot.forceEmitNextStep = true;
        if (!outHandles.empty()) outHandles[i] = cmd.handle;
        break;
      }

      case PhysicsCommandKind::MoveKinematic: {
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        std::array<float, 4> q{};
        (void)tryNormalizeQuat(cmd.rotation, q);
        slot.hasPendingKinematicTarget = true;
        slot.kinematicTargetPos = cmd.position;
        slot.kinematicTargetRot = q;
        slot.forceEmitNextStep = true;
        if (!outHandles.empty()) outHandles[i] = cmd.handle;
        break;
      }

      case PhysicsCommandKind::Teleport: {
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        std::array<float, 4> q{};
        (void)tryNormalizeQuat(cmd.rotation, q);
        const bool isMoving = (slot.motionType == MotionType::Dynamic || slot.motionType == MotionType::Kinematic);
        const bool activate = slot.inBroadPhase && isMoving;
        bi.SetPositionAndRotation(slot.joltId, JPH::RVec3(cmd.position[0], cmd.position[1], cmd.position[2]),
                                  JPH::Quat(q[0], q[1], q[2], q[3]),
                                  activate ? JPH::EActivation::Activate : JPH::EActivation::DontActivate);
        if (cmd.clearVelocity && isMoving) {
          bi.SetLinearAndAngularVelocity(slot.joltId, JPH::Vec3::sZero(), JPH::Vec3::sZero());
        }
        slot.hasPendingKinematicTarget = false;
        if (activate) slot.wasActiveLastStep = true;
        slot.teleportedSinceLastStep = true;
        if (!outHandles.empty()) outHandles[i] = cmd.handle;
        break;
      }
    }
  }

  return Result<std::uint32_t, PhysicsError>::Ok(static_cast<std::uint32_t>(commands.size()));
#endif
}

Result<ShapeHandle, PhysicsError> PhysicsWorld::createShapeFromBlob(std::span<const std::uint8_t> blob) {
  using R = Result<ShapeHandle, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)blob;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "createShapeFromBlob must be called on the owner thread."});
  }
  ShapeBlobInfo info{};
  auto restored = detail::restoreJoltShapeFromBlob(blob, &info);
  if (restored.isErr()) return R::Err(restored.error());

  const std::uint32_t slotIdx = impl_->allocateShapeSlotIndex();
  Impl::ShapeSlotEntry& slot = impl_->shapeSlots[slotIdx];
  slot.generation = (slot.generation == 0u || slot.generation == 0xFFFFFFFFu) ? 1u : (slot.generation + 1u);
  slot.occupied = true;
  slot.kind = info.shapeKind;
  slot.isDynamicCompatible = info.isDynamicCompatible;
  {
    detail::Fnv1a64 sh;
    sh.updateU8(static_cast<std::uint8_t>(info.shapeKind));
    sh.updateU8(info.isDynamicCompatible ? 1u : 0u);
    sh.updateBytes(blob.data(), blob.size());
    slot.geometryHash = sh.value();
  }
  slot.shape = restored.value();
  return R::Ok(ShapeHandle{impl_->worldId, slotIdx, slot.generation});
#endif
}

Result<bool, PhysicsError> PhysicsWorld::destroyShape(ShapeHandle shape) {
  using R = Result<bool, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)shape;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "destroyShape must be called on the owner thread."});
  }
  if (!impl_->isValidShapeHandle(shape)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "ShapeHandle is invalid or already destroyed."});
  }
  Impl::ShapeSlotEntry& slot = impl_->shapeSlots[shape.slot];
  slot.shape = nullptr;
  slot.occupied = false;
  impl_->freeShapeSlots.push_back(shape.slot);
  return R::Ok(true);
#endif
}

Result<std::array<float, 3>, PhysicsError> PhysicsWorld::getBodyCenterOfMass(BodyHandle handle) const {
  using R = Result<std::array<float, 3>, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)handle;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "getBodyCenterOfMass must be called on the owner thread."});
  }
  if (!impl_->isValidHandle(handle)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "BodyHandle is invalid or stale."});
  }
  const JPH::BodyInterface& bi = impl_->physicsSystem->GetBodyInterfaceNoLock();
  const JPH::RVec3 com = bi.GetCenterOfMassPosition(impl_->slots[handle.slot].joltId);
  return R::Ok(std::array<float, 3>{static_cast<float>(com.GetX()), static_cast<float>(com.GetY()),
                                    static_cast<float>(com.GetZ())});
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::extractDebugSegments(
    const DebugDrawOptions& options,
    std::span<DebugLineSegment> outSegments,
    std::uint32_t* outRequired) const {
  if (outRequired != nullptr) *outRequired = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)options;
  (void)outSegments;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "extractDebugSegments must be called on the owner thread."});
  }

  const std::uint32_t maxSegs =
      options.maxSegments == 0u ? 65536u : std::min<std::uint32_t>(options.maxSegments, 65536u);
  const bool drawSolid = (options.flags & toMask(DebugDrawFlags::SolidBodies)) != 0u;
  const bool drawTriggers = (options.flags & toMask(DebugDrawFlags::Triggers)) != 0u;
  const bool drawSleeping = (options.flags & toMask(DebugDrawFlags::Sleeping)) != 0u;
  const bool drawCom = (options.flags & toMask(DebugDrawFlags::CenterOfMass)) != 0u;
  const bool drawJoints = (options.flags & toMask(DebugDrawFlags::Joints)) != 0u;
  const bool drawVehicles = (options.flags & toMask(DebugDrawFlags::Vehicles)) != 0u;

  impl_->scratchDebugLines.clear();
  const JPH::BodyInterface& bi = impl_->physicsSystem->GetBodyInterfaceNoLock();

  constexpr std::array<float, 4> kColorStatic = {0.25f, 0.90f, 0.40f, 0.92f};
  constexpr std::array<float, 4> kColorDynamic = {0.20f, 0.82f, 1.00f, 0.95f};
  constexpr std::array<float, 4> kColorSleeping = {0.50f, 0.62f, 0.72f, 0.80f};
  constexpr std::array<float, 4> kColorKinematic = {1.00f, 0.76f, 0.18f, 0.95f};
  constexpr std::array<float, 4> kColorTrigger = {0.95f, 0.35f, 0.95f, 0.92f};
  constexpr std::array<float, 4> kColorCom = {1.00f, 0.30f, 0.30f, 1.00f};

  for (std::uint32_t slotIdx = 0u;
       slotIdx < static_cast<std::uint32_t>(impl_->slots.size()) && impl_->scratchDebugLines.size() < maxSegs;
       ++slotIdx) {
    const Impl::SlotEntry& slot = impl_->slots[slotIdx];
    if (!slot.occupied || !slot.inBroadPhase || slot.isCharacterInnerProxy) continue;
    if (slot.isTrigger && !drawTriggers) continue;
    if (!slot.isTrigger && !drawSolid) continue;

    const bool isDynamic = (slot.motionType == MotionType::Dynamic);
    const bool isActive = bi.IsActive(slot.joltId);
    if (!slot.isTrigger && isDynamic && !isActive && !drawSleeping) continue;

    const JPH::RefConst<JPH::Shape> shape = bi.GetShape(slot.joltId);
    if (shape == nullptr) continue;

    std::array<float, 4> color = kColorStatic;
    if (slot.isTrigger) {
      color = kColorTrigger;
    } else if (slot.motionType == MotionType::Kinematic) {
      color = kColorKinematic;
    } else if (isDynamic) {
      color = isActive ? kColorDynamic : kColorSleeping;
    }

    const JPH::RMat44 comTransform = bi.GetCenterOfMassTransform(slot.joltId);
    detail::appendJoltShapeWireframe(shape.GetPtr(), comTransform, JPH::Vec3::sOne(), color, maxSegs,
                                     impl_->scratchDebugLines);

    if (drawCom && impl_->scratchDebugLines.size() + 3u <= maxSegs) {
      const JPH::RVec3 c = comTransform.GetTranslation();
      constexpr float kCross = 0.08f;
      const float cx = static_cast<float>(c.GetX());
      const float cy = static_cast<float>(c.GetY());
      const float cz = static_cast<float>(c.GetZ());
      impl_->scratchDebugLines.push_back({{cx - kCross, cy, cz}, {cx + kCross, cy, cz}, kColorCom});
      impl_->scratchDebugLines.push_back({{cx, cy - kCross, cz}, {cx, cy + kCross, cz}, kColorCom});
      impl_->scratchDebugLines.push_back({{cx, cy, cz - kCross}, {cx, cy, cz + kCross}, kColorCom});
    }
  }

  if (drawSolid) {
    for (const Impl::CharacterSlotEntry& cs : impl_->characterSlots) {
      if (!cs.occupied || cs.character == nullptr || impl_->scratchDebugLines.size() >= maxSegs) continue;
      detail::appendCharacterDebugWireframe(*cs.character, cs.radius, cs.height, maxSegs, impl_->scratchDebugLines);
    }
  }

  if (drawJoints) {
    for (const Impl::JointSlotEntry& js : impl_->jointSlots) {
      if (!js.occupied || js.constraint == nullptr || impl_->scratchDebugLines.size() >= maxSegs) continue;
      detail::appendJointDebugWireframe(*js.constraint, js.kind, js.broken, maxSegs, impl_->scratchDebugLines);
    }
    for (const Impl::RagdollSlotEntry& rs : impl_->ragdollSlots) {
      if (!rs.occupied || !rs.inPhysicsSystem || rs.ragdoll == nullptr || impl_->scratchDebugLines.size() >= maxSegs) {
        continue;
      }
      detail::appendRagdollJointDebugWireframe(*rs.ragdoll, maxSegs, impl_->scratchDebugLines);
    }
  }

  if (drawVehicles) {
    for (const Impl::VehicleSlotEntry& vs : impl_->vehicleSlots) {
      if (!vs.occupied || vs.constraint == nullptr || impl_->scratchDebugLines.size() >= maxSegs) continue;
      detail::appendVehicleDebugWireframe(*vs.constraint, maxSegs, impl_->scratchDebugLines);
    }
  }

  const std::uint32_t required = static_cast<std::uint32_t>(impl_->scratchDebugLines.size());
  if (outRequired != nullptr) *outRequired = required;
  if (required == 0u) return Result<std::uint32_t, PhysicsError>::Ok(0u);
  if (outSegments.size() < required) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::BufferTooSmall,
                     "Output debug segment buffer capacity is smaller than required segment count."});
  }
  std::copy_n(impl_->scratchDebugLines.data(), required, outSegments.data());
  return Result<std::uint32_t, PhysicsError>::Ok(required);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::step(float fixedDt, std::uint64_t tickIndex) {
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)fixedDt;
  (void)tickIndex;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld::step must be called on the owner thread."});
  }
  return stepFromBatchWorker(fixedDt, tickIndex);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::stepFromBatchWorker(float fixedDt, std::uint64_t tickIndex) {
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)fixedDt;
  (void)tickIndex;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!std::isfinite(fixedDt) || !(fixedDt > 0.0f)) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::InvalidArgument, "PhysicsWorld::step fixedDt must be finite and > 0."});
  }
  if (impl_->hasStepped && tickIndex <= impl_->lastTickIndex) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused,
                     "PhysicsWorld::step tickIndex must strictly advance (duplicate/re-entrant tick rejected)."});
  }

  JPH::BodyInterface& bi = impl_->physicsSystem->GetBodyInterfaceNoLock();

  // Stage 1: Apply deferred MoveKinematic targets (exact fixedDt) and single-step AddForce accumulations before characters & Update (ADR 0388 D2).
  for (Impl::SlotEntry& slot : impl_->slots) {
    if (!slot.occupied || !slot.inBroadPhase || slot.isCharacterInnerProxy || slot.isRagdollPart) continue;
    if (slot.hasPendingKinematicTarget && slot.motionType == MotionType::Kinematic) {
      bi.MoveKinematic(slot.joltId,
                       JPH::RVec3(slot.kinematicTargetPos[0], slot.kinematicTargetPos[1], slot.kinematicTargetPos[2]),
                       JPH::Quat(slot.kinematicTargetRot[0], slot.kinematicTargetRot[1], slot.kinematicTargetRot[2],
                                 slot.kinematicTargetRot[3]),
                       fixedDt);
      slot.hasPendingKinematicTarget = false;
      slot.forceEmitNextStep = true;
    }
    if (slot.motionType == MotionType::Dynamic &&
        (slot.pendingForce[0] != 0.0f || slot.pendingForce[1] != 0.0f || slot.pendingForce[2] != 0.0f)) {
      bi.AddForce(slot.joltId, JPH::Vec3(slot.pendingForce[0], slot.pendingForce[1], slot.pendingForce[2]));
      slot.pendingForce = {0.0f, 0.0f, 0.0f};
      slot.forceEmitNextStep = true;
    }
  }

  impl_->contactListener.clearStepBuffers();
  impl_->scratchCharContacts.clear();
  impl_->scratchCharRemovals.clear();
  impl_->scratchTriggerPairs.clear();
  impl_->lastCharacterStates.clear();

  // Stage 2: Update all enabled CharacterVirtual instances in deterministic ascending slot order (ADR 0388 D2).
  {
    class P3CharacterContactListener final : public JPH::CharacterContactListener {
     public:
      P3CharacterContactListener(Impl* impl, Impl::CharacterSlotEntry* owner, bool allowSliding) noexcept
          : impl_(impl), owner_(owner), allowSliding_(allowSliding) {}

      bool OnContactValidate(const JPH::CharacterVirtual*,
                             const JPH::CharacterContact& inContact) override {
        const Impl::SlotEntry* other = impl_->tryResolveJoltBody(inContact.mBodyB);
        if (other == nullptr || !other->inBroadPhase) return false;
        if (owner_->innerBodyHandle.isValid() && other->joltId == impl_->slots[owner_->innerBodyHandle.slot].joltId) {
          return false;
        }
        return ((owner_->layerBits & other->collisionMask) != 0u) &&
               ((other->layerBits & owner_->collisionMask) != 0u);
      }

      bool OnCharacterContactValidate(const JPH::CharacterVirtual*,
                                      const JPH::CharacterContact& inContact) override {
        const Impl::CharacterSlotEntry* other = impl_->tryResolveCharacterByJoltPtr(inContact.mCharacterB);
        if (other == nullptr) return false;
        return ((owner_->layerBits & other->collisionMask) != 0u) &&
               ((other->layerBits & owner_->collisionMask) != 0u);
      }

      void OnContactAdded(const JPH::CharacterVirtual*,
                          const JPH::CharacterContact& inContact,
                          JPH::CharacterContactSettings& ioSettings) override {
        recordBodyContact(inContact.mBodyB, inContact.mSubShapeIDB, inContact.mPosition, inContact.mContactNormal,
                          ioSettings);
      }

      void OnContactPersisted(const JPH::CharacterVirtual*,
                              const JPH::CharacterContact& inContact,
                              JPH::CharacterContactSettings& ioSettings) override {
        recordBodyContact(inContact.mBodyB, inContact.mSubShapeIDB, inContact.mPosition, inContact.mContactNormal,
                          ioSettings);
      }

      void OnContactRemoved(const JPH::CharacterVirtual*,
                            const JPH::BodyID& inBodyID2,
                            const JPH::SubShapeID& inSubShapeID2) override {
        detail::RawContactRemoval rem{};
        rem.bodyId1 = owner_->identityRawId;
        rem.bodyId2 = inBodyID2.GetIndexAndSequenceNumber();
        rem.subShapeId1 = 0xFFFFFFFEu;
        rem.subShapeId2 = inSubShapeID2.GetValue();
        impl_->scratchCharRemovals.push_back(rem);
      }

      void OnCharacterContactAdded(const JPH::CharacterVirtual*,
                                   const JPH::CharacterContact&,
                                   JPH::CharacterContactSettings& ioSettings) override {
        ioSettings.mCanPushCharacter = true;
        ioSettings.mCanReceiveImpulses = false;
        allowSliding_ = true;
      }

      void OnCharacterContactPersisted(const JPH::CharacterVirtual*,
                                       const JPH::CharacterContact&,
                                       JPH::CharacterContactSettings& ioSettings) override {
        ioSettings.mCanPushCharacter = true;
        ioSettings.mCanReceiveImpulses = false;
        allowSliding_ = true;
      }

      void OnContactSolve(const JPH::CharacterVirtual* inCharacter,
                          const JPH::BodyID&,
                          const JPH::SubShapeID&,
                          JPH::RVec3Arg,
                          JPH::Vec3Arg inContactNormal,
                          JPH::Vec3Arg inContactVelocity,
                          const JPH::PhysicsMaterial*,
                          JPH::Vec3Arg,
                          JPH::Vec3& ioNewCharacterVelocity) override {
        if (!allowSliding_ && inContactVelocity.IsNearZero() && !inCharacter->IsSlopeTooSteep(inContactNormal)) {
          ioNewCharacterVelocity = JPH::Vec3::sZero();
        }
      }

     private:
      void recordBodyContact(const JPH::BodyID& inBodyID2,
                             const JPH::SubShapeID& inSubShapeID2,
                             JPH::RVec3Arg inContactPosition,
                             JPH::Vec3Arg inContactNormal,
                             JPH::CharacterContactSettings& ioSettings) {
        const Impl::SlotEntry* other = impl_->tryResolveJoltBody(inBodyID2);
        if (other == nullptr) return;
        if (other->isTrigger) {
          ioSettings.mCanPushCharacter = false;
          ioSettings.mCanReceiveImpulses = false;
          impl_->scratchTriggerPairs.emplace_back(inBodyID2.GetIndexAndSequenceNumber(), owner_->identityRawId);
          return;
        }
        ioSettings.mCanPushCharacter = true;
        ioSettings.mCanReceiveImpulses = owner_->pushDynamicBodies;
        if (other->motionType != MotionType::Static) allowSliding_ = true;

        detail::RawContactSnapshot snap{};
        snap.bodyId1 = owner_->identityRawId;
        snap.bodyId2 = inBodyID2.GetIndexAndSequenceNumber();
        snap.subShapeId1 = 0xFFFFFFFEu;
        snap.subShapeId2 = inSubShapeID2.GetValue();
        snap.point = {static_cast<float>(inContactPosition.GetX()), static_cast<float>(inContactPosition.GetY()),
                      static_cast<float>(inContactPosition.GetZ())};
        snap.normal = {-inContactNormal.GetX(), -inContactNormal.GetY(), -inContactNormal.GetZ()};
        snap.penetrationDepth = 0.0f;
        snap.normalImpulse = 0.0f;
        impl_->scratchCharContacts.push_back(snap);
      }

      Impl* impl_;
      Impl::CharacterSlotEntry* owner_;
      bool allowSliding_;
    };

    class CharacterSelfAndLayerBodyFilter final : public JPH::BodyFilter {
     public:
      CharacterSelfAndLayerBodyFilter(const Impl* impl, const Impl::CharacterSlotEntry& cs) noexcept
          : impl_(impl), cs_(cs) {}

      bool ShouldCollide(const JPH::BodyID& inBodyID) const override {
        const Impl::SlotEntry* other = impl_->tryResolveJoltBody(inBodyID);
        if (other == nullptr || !other->inBroadPhase) return false;
        if (cs_.innerBodyHandle.isValid() && other->joltId == impl_->slots[cs_.innerBodyHandle.slot].joltId) {
          return false;
        }
        if (other->isCharacterInnerProxy) return false;  // Character-vs-character handled by CharacterVsCharacterCollisionSimple.
        return ((cs_.layerBits & other->collisionMask) != 0u) && ((other->layerBits & cs_.collisionMask) != 0u);
      }

     private:
      const Impl* impl_;
      const Impl::CharacterSlotEntry& cs_;
    };

    const JPH::Vec3 worldGravity = impl_->physicsSystem->GetGravity();
    const auto bpFilter = impl_->physicsSystem->GetDefaultBroadPhaseLayerFilter(layers::kMoving);
    const auto objFilter = impl_->physicsSystem->GetDefaultLayerFilter(layers::kMoving);
    const JPH::ShapeFilter shapeFilter{};

    for (std::uint32_t cSlot = 0u; cSlot < static_cast<std::uint32_t>(impl_->characterSlots.size()); ++cSlot) {
      Impl::CharacterSlotEntry& cs = impl_->characterSlots[cSlot];
      if (!cs.occupied || cs.character == nullptr) continue;

      JPH::CharacterVirtual& cv = *cs.character;
      CharacterControlInput ctrl{};
      if (cs.hasPendingControl) {
        ctrl = cs.pendingControl;
        cs.lastGravityFactor = ctrl.gravityFactor;
        cs.lastAirControl = ctrl.airControl;
        cs.lastJumpSpeed = ctrl.jumpSpeed;
        cs.lastCoyoteTime = ctrl.coyoteTime;
        cs.lastJumpBufferTime = ctrl.jumpBufferTime;
        cs.hasPendingControl = false;
      } else {
        ctrl.gravityFactor = cs.lastGravityFactor;
        ctrl.airControl = cs.lastAirControl;
        ctrl.jumpSpeed = cs.lastJumpSpeed;
        ctrl.coyoteTime = cs.lastCoyoteTime;
        ctrl.jumpBufferTime = cs.lastJumpBufferTime;
      }

      if ((ctrl.flags & toMask(CharacterControlFlags::ApplyRotation)) != 0u) {
        std::array<float, 4> nq{};
        if (tryNormalizeQuat(ctrl.facingRotation, nq)) {
          cv.SetRotation(JPH::Quat(nq[0], nq[1], nq[2], nq[3]));
        }
      }

      // Refresh moving-platform velocity after Stage 1 MoveKinematic.
      cv.UpdateGroundVelocity();

      const JPH::RVec3 prevPos = cv.GetPosition();
      const auto preGroundState = cv.GetGroundState();
      const bool wasGrounded = (preGroundState == JPH::CharacterBase::EGroundState::OnGround);
      const bool jumpPressed = (ctrl.flags & toMask(CharacterControlFlags::JumpPressed)) != 0u;
      cs.jumpBufferTimer = jumpPressed ? ctrl.jumpBufferTime : std::max(0.0f, cs.jumpBufferTimer - fixedDt);
      cs.coyoteTimer = wasGrounded ? ctrl.coyoteTime : std::max(0.0f, cs.coyoteTimer - fixedDt);
      const bool doJump = (cs.jumpBufferTimer > 0.0f && cs.coyoteTimer > 0.0f && ctrl.jumpSpeed > 0.0f);
      if (doJump) {
        cs.jumpBufferTimer = 0.0f;
        cs.coyoteTimer = 0.0f;
      }

      const bool useRootMotion = (ctrl.flags & toMask(CharacterControlFlags::UseRootMotion)) != 0u;
      const float wishX = useRootMotion ? (ctrl.rootMotionDelta[0] / fixedDt) : ctrl.desiredVelocity[0];
      const float wishZ = useRootMotion ? (ctrl.rootMotionDelta[2] / fixedDt) : ctrl.desiredVelocity[2];

      const JPH::Vec3 currVel = cv.GetLinearVelocity();
      const JPH::Vec3 groundVel = cs.inheritGroundVelocity ? cv.GetGroundVelocity() : JPH::Vec3::sZero();
      const JPH::Vec3 effGravity = worldGravity * ctrl.gravityFactor;
      const bool movingTowardsGround = (currVel.GetY() - groundVel.GetY()) < 0.1f;

      JPH::Vec3 newVel = JPH::Vec3::sZero();
      bool allowSliding = true;
      bool enableStick = false;
      bool enableStairs = false;

      if (doJump) {
        float hx = 0.0f;
        float hz = 0.0f;
        if (wasGrounded) {
          hx = groundVel.GetX() + wishX;
          hz = groundVel.GetZ() + wishZ;
        } else {
          const float blend = std::clamp(ctrl.airControl * 10.0f * fixedDt, 0.0f, 1.0f);
          hx = currVel.GetX() + (wishX - currVel.GetX()) * blend;
          hz = currVel.GetZ() + (wishZ - currVel.GetZ()) * blend;
        }
        const float vy = (wasGrounded ? groundVel.GetY() : 0.0f) + ctrl.jumpSpeed + effGravity.GetY() * fixedDt;
        newVel = JPH::Vec3(hx, vy, hz);
        allowSliding = true;
      } else if (wasGrounded && movingTowardsGround) {
        float vy = groundVel.GetY() + effGravity.GetY() * fixedDt;
        if (useRootMotion && (ctrl.flags & toMask(CharacterControlFlags::RootMotionIncludeY)) != 0u) {
          vy = ctrl.rootMotionDelta[1] / fixedDt;
        } else if ((ctrl.flags & toMask(CharacterControlFlags::OverrideVerticalVelocity)) != 0u) {
          vy = ctrl.desiredVelocity[1];
        }
        newVel = JPH::Vec3(groundVel.GetX() + wishX, vy, groundVel.GetZ() + wishZ);
        allowSliding = (std::fabs(wishX) > 1e-4f || std::fabs(wishZ) > 1e-4f || !groundVel.IsNearZero());
        enableStick = (ctrl.flags & toMask(CharacterControlFlags::DisableStickToFloor)) == 0u &&
                      cs.stickToFloorStepDown > 0.0f;
        enableStairs = (ctrl.flags & toMask(CharacterControlFlags::DisableStepUp)) == 0u && cs.maxStepHeight > 0.0f;
      } else {
        const float blend = std::clamp(ctrl.airControl * 10.0f * fixedDt, 0.0f, 1.0f);
        const float hx = currVel.GetX() + (wishX - currVel.GetX()) * blend;
        const float hz = currVel.GetZ() + (wishZ - currVel.GetZ()) * blend;
        float vy = currVel.GetY() + effGravity.GetY() * fixedDt;
        if (useRootMotion && (ctrl.flags & toMask(CharacterControlFlags::RootMotionIncludeY)) != 0u) {
          vy = ctrl.rootMotionDelta[1] / fixedDt;
        } else if ((ctrl.flags & toMask(CharacterControlFlags::OverrideVerticalVelocity)) != 0u) {
          vy = ctrl.desiredVelocity[1];
        }
        newVel = JPH::Vec3(hx, vy, hz);
        allowSliding = true;
      }

      cv.SetLinearVelocity(newVel);

      JPH::CharacterVirtual::ExtendedUpdateSettings extSettings{};
      extSettings.mStickToFloorStepDown =
          enableStick ? JPH::Vec3(0.0f, -cs.stickToFloorStepDown, 0.0f) : JPH::Vec3::sZero();
      extSettings.mWalkStairsStepUp = enableStairs ? JPH::Vec3(0.0f, cs.maxStepHeight, 0.0f) : JPH::Vec3::sZero();
      extSettings.mWalkStairsMinStepForward = 0.02f;
      extSettings.mWalkStairsStepForwardTest = 0.15f;

      P3CharacterContactListener charListener(impl_.get(), &cs, allowSliding);
      CharacterSelfAndLayerBodyFilter bodyFilter(impl_.get(), cs);
      cv.SetListener(&charListener);
      cv.ExtendedUpdate(fixedDt, effGravity, extSettings, bpFilter, objFilter, bodyFilter, shapeFilter,
                        *impl_->tempAllocator);
      cv.SetListener(nullptr);

      const JPH::RVec3 newPos = cv.GetPosition();
      const std::array<float, 3> disp{static_cast<float>(newPos.GetX() - prevPos.GetX()),
                                      static_cast<float>(newPos.GetY() - prevPos.GetY()),
                                      static_cast<float>(newPos.GetZ() - prevPos.GetZ())};
      std::uint32_t extraFlags = 0u;
      if (doJump) extraFlags |= toMask(CharacterStateFlags::Jumped);
      if (cs.teleportedSinceLastStep) {
        extraFlags |= toMask(CharacterStateFlags::Teleported);
        cs.teleportedSinceLastStep = false;
      }
      if (!doJump && wasGrounded && cv.GetGroundState() == JPH::CharacterBase::EGroundState::OnGround) {
        const float horizLen = std::sqrt(disp[0] * disp[0] + disp[2] * disp[2]);
        const float ny = std::clamp(cv.GetGroundNormal().GetY(), 0.1f, 1.0f);
        const float expectedRampRise = horizLen * std::sqrt(std::max(0.0f, 1.0f - ny * ny)) / ny;
        if (disp[1] > expectedRampRise + 0.03f) {
          extraFlags |= toMask(CharacterStateFlags::SteppedUp);
        } else if (disp[1] < -0.005f && enableStick) {
          extraFlags |= toMask(CharacterStateFlags::StuckToFloor);
        }
      }

      impl_->snapshotCharacterState(cs, cSlot, disp, extraFlags);
      impl_->lastCharacterStates.push_back(cs.latestState);
    }
  }

  // Stage 2b: Apply pending Ragdoll and Vehicle controls before PhysicsSystem::Update (ADR 0393 D1/D2).
  for (Impl::RagdollSlotEntry& rs : impl_->ragdollSlots) {
    if (!rs.occupied || rs.ragdoll == nullptr) continue;
    if (rs.hasPendingControl) {
      RagdollControlInput ctrl = rs.pendingControl;
      if (ctrl.driveDeltaTime <= 0.0f) ctrl.driveDeltaTime = fixedDt;
      detail::applyJoltRagdollModeAndPose(*rs.ragdoll, *impl_->physicsSystem, rs.mode, rs.inPhysicsSystem, ctrl,
                                          rs.targetPoses);
      impl_->syncRagdollLimbSlots(rs);
      rs.hasPendingControl = false;
    } else if (rs.mode == RagdollMode::Kinematic && rs.inPhysicsSystem && rs.targetPoses.size() == rs.partCount) {
      RagdollControlInput hold{};
      hold.flags = toMask(RagdollControlFlags::DriveKinematics);
      hold.driveDeltaTime = fixedDt;
      detail::applyJoltRagdollModeAndPose(*rs.ragdoll, *impl_->physicsSystem, rs.mode, rs.inPhysicsSystem, hold,
                                          rs.targetPoses);
    }
  }
  for (Impl::VehicleSlotEntry& vs : impl_->vehicleSlots) {
    if (!vs.occupied || vs.constraint == nullptr || !vs.hasPendingControl) continue;
    detail::applyJoltVehicleControl(*vs.constraint, *impl_->physicsSystem, vs.pendingControl);
    vs.hasPendingControl = false;
  }

  // Stage 3: Advance rigid bodies via PhysicsSystem::Update(fixedDt, 1).
  const JPH::EPhysicsUpdateError err =
      impl_->physicsSystem->Update(fixedDt, /*inCollisionSteps=*/1, impl_->tempAllocator.get(), impl_->jobSystem.get());
  if (err != JPH::EPhysicsUpdateError::None) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::SimulationError, formatUpdateError(err)});
  }

  // Collect changed poses and active dynamic count (skipping internal character proxies and ragdoll limbs).
  impl_->lastChanges.clear();
  std::uint32_t activeDyn = 0u;

  for (std::uint32_t slotIdx = 0u; slotIdx < static_cast<std::uint32_t>(impl_->slots.size()); ++slotIdx) {
    Impl::SlotEntry& slot = impl_->slots[slotIdx];
    if (!slot.occupied || slot.isCharacterInnerProxy || slot.isRagdollPart) continue;

    const bool isDynamic = (slot.motionType == MotionType::Dynamic);
    const bool isKinematic = (slot.motionType == MotionType::Kinematic);
    const bool isMoving = isDynamic || isKinematic;
    const bool isActiveNow = isMoving && slot.inBroadPhase && bi.IsActive(slot.joltId);
    if (isDynamic && isActiveNow) ++activeDyn;

    const bool justSlept = isDynamic && slot.wasActiveLastStep && !isActiveNow;
    const bool emit = isActiveNow || justSlept || slot.teleportedSinceLastStep || slot.forceEmitNextStep;
    if (emit) {
      JPH::RVec3 pos;
      JPH::Quat rot;
      bi.GetPositionAndRotation(slot.joltId, pos, rot);
      const JPH::Vec3 linVel = isMoving ? bi.GetLinearVelocity(slot.joltId) : JPH::Vec3::sZero();
      const JPH::Vec3 angVel = isMoving ? bi.GetAngularVelocity(slot.joltId) : JPH::Vec3::sZero();

      std::uint32_t flags = 0u;
      if (isDynamic && !isActiveNow) flags |= toMask(BodyStateFlags::IsSleeping);
      if (justSlept) flags |= toMask(BodyStateFlags::JustSlept);
      if (slot.teleportedSinceLastStep) flags |= toMask(BodyStateFlags::Teleported);

      BodyState st{};
      st.handle = BodyHandle{impl_->worldId, slotIdx, slot.generation};
      st.entity = slot.entity;
      st.position = {static_cast<float>(pos.GetX()), static_cast<float>(pos.GetY()), static_cast<float>(pos.GetZ())};
      st.rotation = {rot.GetX(), rot.GetY(), rot.GetZ(), rot.GetW()};
      st.linearVelocity = {linVel.GetX(), linVel.GetY(), linVel.GetZ()};
      st.angularVelocity = {angVel.GetX(), angVel.GetY(), angVel.GetZ()};
      st.flags = flags;
      impl_->lastChanges.push_back(st);
    }

    slot.wasActiveLastStep = isActiveNow;
    slot.teleportedSinceLastStep = false;
    slot.forceEmitNextStep = false;
  }

  // Evaluate post-step joint state and break thresholds in deterministic ascending slot order (ADR 0390 D2).
  for (std::uint32_t jIdx = 0u; jIdx < static_cast<std::uint32_t>(impl_->jointSlots.size()); ++jIdx) {
    Impl::JointSlotEntry& js = impl_->jointSlots[jIdx];
    if (!js.occupied || js.constraint == nullptr) continue;
    const bool brokeNow = detail::evaluateJoltJointStateAndBreak(
        *js.constraint, js.kind, fixedDt, js.breakForce, js.breakTorque, js.broken, js.latestState);
    if (brokeNow) {
      if (js.activeDisabledPair) {
        impl_->contactListener.removeDisabledBodyPair(js.disabledPairKey);
        js.activeDisabledPair = false;
      }
      impl_->wakeJointBodies(js);
    }
  }

  // Stage 3b: Snapshot post-step Ragdoll limb poses and Vehicle telemetry in deterministic ascending slot order (ADR 0393 D1/D2).
  for (std::uint32_t rIdx = 0u; rIdx < static_cast<std::uint32_t>(impl_->ragdollSlots.size()); ++rIdx) {
    Impl::RagdollSlotEntry& rs = impl_->ragdollSlots[rIdx];
    if (!rs.occupied || rs.ragdoll == nullptr) continue;
    detail::snapshotJoltRagdollPoses(*rs.ragdoll, *impl_->physicsSystem, rs.inPhysicsSystem,
                                     RagdollHandle{impl_->worldId, rIdx, rs.generation}, rs.partEntities,
                                     rs.latestPoses);
  }
  const auto resolveContactEntity = [this](JPH::BodyID bid) -> EntityRef {
    const Impl::SlotEntry* s = impl_->tryResolveJoltBody(bid);
    return (s != nullptr) ? s->entity : EntityRef{};
  };
  for (std::uint32_t vIdx = 0u; vIdx < static_cast<std::uint32_t>(impl_->vehicleSlots.size()); ++vIdx) {
    Impl::VehicleSlotEntry& vs = impl_->vehicleSlots[vIdx];
    if (!vs.occupied || vs.constraint == nullptr) continue;
    detail::snapshotJoltVehicleState(*vs.constraint, VehicleHandle{impl_->worldId, vIdx, vs.generation},
                                     vs.chassisBody, vs.chassisEntity, vs.tagId, vs.wheelEntities,
                                     resolveContactEntity, vs.latestState, vs.latestWheelStates);
  }

  // Stage 4: Authoritative end-of-step Trigger overlap queries covering awake, sleeping, stationary, kinematic bodies & full outer character capsules (ADR 0382 D3, ADR 0388 D2).
  const JPH::NarrowPhaseQuery& npq = impl_->physicsSystem->GetNarrowPhaseQueryNoLock();
  JPH::CollideShapeSettings triggerCollideSettings{};
  triggerCollideSettings.mActiveEdgeMode = JPH::EActiveEdgeMode::CollideWithAll;
  triggerCollideSettings.mBackFaceMode = JPH::EBackFaceMode::CollideWithBackFaces;

  for (std::uint32_t slotIdx = 0u; slotIdx < static_cast<std::uint32_t>(impl_->slots.size()); ++slotIdx) {
    const Impl::SlotEntry& triggerSlot = impl_->slots[slotIdx];
    if (!triggerSlot.occupied || !triggerSlot.inBroadPhase || !triggerSlot.isTrigger) continue;

    const JPH::RefConst<JPH::Shape> shape = bi.GetShape(triggerSlot.joltId);
    if (shape == nullptr) continue;
    const JPH::RMat44 comTransform = bi.GetCenterOfMassTransform(triggerSlot.joltId);
    const JPH::RVec3 baseOffset = comTransform.GetTranslation();

    class TriggerOverlapBodyFilter final : public JPH::BodyFilter {
     public:
      TriggerOverlapBodyFilter(const Impl* impl, const Impl::SlotEntry& trigger) noexcept
          : impl_(impl), trigger_(trigger) {}

      bool ShouldCollide(const JPH::BodyID& inBodyID) const override {
        if (inBodyID == trigger_.joltId) return false;
        const Impl::SlotEntry* other = impl_->tryResolveJoltBody(inBodyID);
        if (other == nullptr || !other->inBroadPhase || other->isTrigger) return false;
        return ((trigger_.layerBits & other->collisionMask) != 0u) &&
               ((other->layerBits & trigger_.collisionMask) != 0u);
      }

     private:
      const Impl* impl_;
      const Impl::SlotEntry& trigger_;
    };

    const JPH::ObjectLayer triggerObjLayer =
        (triggerSlot.motionType == MotionType::Static) ? layers::kStaticSensor : layers::kMoving;
    const auto bpFilter = impl_->physicsSystem->GetDefaultBroadPhaseLayerFilter(triggerObjLayer);
    const auto objFilter = impl_->physicsSystem->GetDefaultLayerFilter(triggerObjLayer);
    TriggerOverlapBodyFilter bodyFilter(impl_.get(), triggerSlot);
    JPH::AllHitCollisionCollector<JPH::CollideShapeCollector> collector;
    npq.CollideShape(shape.GetPtr(), JPH::Vec3::sOne(), comTransform, triggerCollideSettings, baseOffset, collector,
                     bpFilter, objFilter, bodyFilter);

    const std::uint32_t triggerRawId = triggerSlot.joltId.GetIndexAndSequenceNumber();
    for (const JPH::CollideShapeResult& hit : collector.mHits) {
      impl_->scratchTriggerPairs.emplace_back(triggerRawId, hit.mBodyID2.GetIndexAndSequenceNumber());
    }

    // Also test every active CharacterVirtual outer capsule directly so edge/stationary overlaps match outer radius even if inner body is disabled.
    for (const Impl::CharacterSlotEntry& cs : impl_->characterSlots) {
      if (!cs.occupied || cs.character == nullptr) continue;
      if (((triggerSlot.layerBits & cs.collisionMask) == 0u) || ((cs.layerBits & triggerSlot.collisionMask) == 0u)) {
        continue;
      }
      const JPH::Shape* charShape = cs.character->GetShape();
      if (charShape == nullptr) continue;
      const JPH::Mat44 t1 = comTransform.PostTranslated(-baseOffset).ToMat44();
      const JPH::Mat44 t2 = cs.character->GetCenterOfMassTransform().PostTranslated(-baseOffset).ToMat44();
      JPH::AnyHitCollisionCollector<JPH::CollideShapeCollector> charTrigCollector;
      JPH::CollisionDispatch::sCollideShapeVsShape(shape.GetPtr(), charShape, JPH::Vec3::sOne(), JPH::Vec3::sOne(), t1,
                                                   t2, JPH::SubShapeIDCreator(), JPH::SubShapeIDCreator(),
                                                   triggerCollideSettings, charTrigCollector);
      if (charTrigCollector.HadHit()) {
        impl_->scratchTriggerPairs.emplace_back(triggerRawId, cs.identityRawId);
      }
    }
  }

  // Merge rigid-body ContactListener snapshots with CharacterContactListener snapshots and reconcile canonically.
  impl_->scratchMergedContacts.clear();
  impl_->scratchMergedContacts.insert(impl_->scratchMergedContacts.end(),
                                      impl_->contactListener.addedAndPersisted().begin(),
                                      impl_->contactListener.addedAndPersisted().end());
  impl_->scratchMergedContacts.insert(impl_->scratchMergedContacts.end(), impl_->scratchCharContacts.begin(),
                                      impl_->scratchCharContacts.end());

  impl_->scratchMergedRemovals.clear();
  impl_->scratchMergedRemovals.insert(impl_->scratchMergedRemovals.end(), impl_->contactListener.removed().begin(),
                                      impl_->contactListener.removed().end());
  impl_->scratchMergedRemovals.insert(impl_->scratchMergedRemovals.end(), impl_->scratchCharRemovals.begin(),
                                      impl_->scratchCharRemovals.end());

  impl_->reconciler.reconcileStep(impl_->bodyIdIdentityMap, impl_->retiredBodyIds, impl_->scratchMergedContacts,
                                  impl_->scratchMergedRemovals, impl_->scratchTriggerPairs, impl_->lastEvents);

  // Purge identity entries only for permanently destroyed bodies AFTER event reconciliation completes.
  for (std::uint32_t destroyedBid : impl_->destroyedBodyIds) {
    impl_->bodyIdIdentityMap.erase(destroyedBid);
  }
  impl_->destroyedBodyIds.clear();
  impl_->retiredBodyIds.clear();

  impl_->lastActiveDynamicCount = activeDyn;
  impl_->hasStepped = true;
  impl_->lastTickIndex = tickIndex;
  ++impl_->stepCount;
  return Result<std::uint32_t, PhysicsError>::Ok(static_cast<std::uint32_t>(impl_->lastChanges.size()));
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::readChanges(
    std::span<BodyState> outStates,
    std::uint32_t* outRequired) const {
  if (outRequired != nullptr) *outRequired = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)outStates;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld::readChanges must be called on the owner thread."});
  }

  const std::uint32_t required = static_cast<std::uint32_t>(impl_->lastChanges.size());
  if (outRequired != nullptr) *outRequired = required;
  if (required == 0u) return Result<std::uint32_t, PhysicsError>::Ok(0u);
  if (outStates.size() < required) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::BufferTooSmall,
                     "Output buffer capacity is smaller than required changed body count."});
  }
  std::copy_n(impl_->lastChanges.data(), required, outStates.data());
  return Result<std::uint32_t, PhysicsError>::Ok(required);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::readEvents(
    std::span<PhysicsEvent> outEvents,
    std::uint32_t* outRequired) const {
  if (outRequired != nullptr) *outRequired = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)outEvents;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld::readEvents must be called on the owner thread."});
  }

  const std::uint32_t required = static_cast<std::uint32_t>(impl_->lastEvents.size());
  if (outRequired != nullptr) *outRequired = required;
  if (required == 0u) return Result<std::uint32_t, PhysicsError>::Ok(0u);
  if (outEvents.size() < required) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::BufferTooSmall,
                     "Output buffer capacity is smaller than required physics event count."});
  }
  std::copy_n(impl_->lastEvents.data(), required, outEvents.data());
  return Result<std::uint32_t, PhysicsError>::Ok(required);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::queryBatch(
    std::span<const PhysicsQuery> queries,
    std::span<PhysicsQueryHit> outHits,
    std::span<PhysicsQueryRange> outRanges,
    std::uint32_t* outRequiredHits) const {
  if (outRequiredHits != nullptr) *outRequiredHits = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)queries;
  (void)outHits;
  (void)outRanges;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld::queryBatch must be called on the owner thread."});
  }
  if (!outRanges.empty() && outRanges.size() != queries.size()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::InvalidArgument, "outRanges size must be 0 or equal to queries.size()."});
  }
  if (queries.empty()) return Result<std::uint32_t, PhysicsError>::Ok(0u);

  // Phase 1: Validate every query upfront before executing.
  for (std::size_t qIdx = 0; qIdx < queries.size(); ++qIdx) {
    const PhysicsQuery& q = queries[qIdx];
    if (!isFinite3(q.origin)) {
      return Result<std::uint32_t, PhysicsError>::Err(
          PhysicsError{PhysicsErrorCode::InvalidArgument, "PhysicsQuery origin must be finite."});
    }
    if (q.ignoreBody.worldId != 0u && q.ignoreBody.worldId != impl_->worldId) {
      return Result<std::uint32_t, PhysicsError>::Err(
          PhysicsError{PhysicsErrorCode::InvalidArgument, "PhysicsQuery ignoreBody belongs to another PhysicsWorld."});
    }
    switch (q.kind) {
      case PhysicsQueryKind::Raycast: {
        std::array<float, 3> dirNorm{};
        if (!tryNormalizeVec3(q.direction, dirNorm)) {
          return Result<std::uint32_t, PhysicsError>::Err(
              PhysicsError{PhysicsErrorCode::InvalidArgument, "Raycast direction must be finite and non-zero."});
        }
        if (!std::isfinite(q.maxDistance) || q.maxDistance < 0.0f) {
          return Result<std::uint32_t, PhysicsError>::Err(
              PhysicsError{PhysicsErrorCode::InvalidArgument, "Raycast maxDistance must be finite and >= 0."});
        }
        break;
      }
      case PhysicsQueryKind::OverlapSphere:
      case PhysicsQueryKind::OverlapBox:
      case PhysicsQueryKind::OverlapCapsule: {
        const ShapeKind sk = (q.kind == PhysicsQueryKind::OverlapSphere)
                                 ? ShapeKind::Sphere
                                 : (q.kind == PhysicsQueryKind::OverlapBox ? ShapeKind::Box : ShapeKind::Capsule);
        if (!isValidShapeParams(sk, q.shapeParams)) {
          return Result<std::uint32_t, PhysicsError>::Err(
              PhysicsError{PhysicsErrorCode::InvalidArgument, "Overlap query shapeParams must be finite and > 0."});
        }
        std::array<float, 4> normQ{};
        if (!tryNormalizeQuat(q.rotation, normQ)) {
          return Result<std::uint32_t, PhysicsError>::Err(
              PhysicsError{PhysicsErrorCode::InvalidArgument, "Overlap query rotation quaternion is invalid."});
        }
        break;
      }
      case PhysicsQueryKind::ShapeCastSphere:
      case PhysicsQueryKind::ShapeCastBox:
      case PhysicsQueryKind::ShapeCastCapsule: {
        const ShapeKind sk = (q.kind == PhysicsQueryKind::ShapeCastSphere)
                                 ? ShapeKind::Sphere
                                 : (q.kind == PhysicsQueryKind::ShapeCastBox ? ShapeKind::Box : ShapeKind::Capsule);
        if (!isValidShapeParams(sk, q.shapeParams)) {
          return Result<std::uint32_t, PhysicsError>::Err(
              PhysicsError{PhysicsErrorCode::InvalidArgument, "ShapeCast query shapeParams must be finite and > 0."});
        }
        std::array<float, 3> dirNorm{};
        if (!tryNormalizeVec3(q.direction, dirNorm)) {
          return Result<std::uint32_t, PhysicsError>::Err(
              PhysicsError{PhysicsErrorCode::InvalidArgument, "ShapeCast direction must be finite and non-zero."});
        }
        if (!std::isfinite(q.maxDistance) || q.maxDistance < 0.0f) {
          return Result<std::uint32_t, PhysicsError>::Err(
              PhysicsError{PhysicsErrorCode::InvalidArgument, "ShapeCast maxDistance must be finite and >= 0."});
        }
        std::array<float, 4> normQ{};
        if (!tryNormalizeQuat(q.rotation, normQ)) {
          return Result<std::uint32_t, PhysicsError>::Err(
              PhysicsError{PhysicsErrorCode::InvalidArgument, "ShapeCast rotation quaternion is invalid."});
        }
        break;
      }
      default:
        return Result<std::uint32_t, PhysicsError>::Err(
            PhysicsError{PhysicsErrorCode::InvalidArgument, "Unknown PhysicsQueryKind."});
    }
  }

  // Phase 2: Execute validated queries into reusable scratch buffers with deterministic tie-breaking.
  impl_->scratchAllQueryHits.clear();
  impl_->scratchQueryRanges.resize(queries.size());
  const JPH::NarrowPhaseQuery& npq = impl_->physicsSystem->GetNarrowPhaseQueryNoLock();
  const JPH::BodyLockInterface& lockIf = impl_->physicsSystem->GetBodyLockInterfaceNoLock();

  class QueryBodyFilter final : public JPH::BodyFilter {
   public:
    QueryBodyFilter(const Impl* impl, const PhysicsQuery& q) noexcept
        : impl_(impl),
          layerMask_(q.layerMask),
          includeTriggers_((q.flags & toMask(PhysicsQueryFlags::IncludeTriggers)) != 0u),
          ignoreBody_(q.ignoreBody),
          hasIgnoreBody_(q.ignoreBody.isValid()),
          ignoreEntity_(q.ignoreEntity),
          hasIgnoreEntity_(!q.ignoreEntity.guid.isNil()) {}

    bool ShouldCollide(const JPH::BodyID& inBodyID) const override {
      std::uint32_t slotIdx = 0u;
      const Impl::SlotEntry* slot = impl_->tryResolveJoltBody(inBodyID, &slotIdx);
      if (slot == nullptr || !slot->inBroadPhase) return false;
      if (!includeTriggers_ && slot->isTrigger) return false;
      if ((slot->layerBits & layerMask_) == 0u) return false;
      if (hasIgnoreBody_ && slotIdx == ignoreBody_.slot && slot->generation == ignoreBody_.generation) return false;
      if (hasIgnoreEntity_ && slot->entity.guid == ignoreEntity_.guid) {
        if (ignoreEntity_.generation == 0u || slot->entity.generation == ignoreEntity_.generation) return false;
      }
      return true;
    }

   private:
    const Impl* impl_;
    std::uint32_t layerMask_;
    bool includeTriggers_;
    BodyHandle ignoreBody_;
    bool hasIgnoreBody_;
    EntityRef ignoreEntity_;
    bool hasIgnoreEntity_;
  };

  for (std::uint32_t qIdx = 0u; qIdx < static_cast<std::uint32_t>(queries.size()); ++qIdx) {
    const PhysicsQuery& q = queries[qIdx];
    impl_->scratchSingleQueryHits.clear();
    const bool closestOnly = (q.flags & toMask(PhysicsQueryFlags::ClosestOnly)) != 0u;
    const bool ignoreBackfaces = (q.flags & toMask(PhysicsQueryFlags::IgnoreBackfaces)) != 0u;
    QueryBodyFilter bodyFilter(impl_.get(), q);

    auto appendHit = [&](const JPH::BodyID& bid, std::uint32_t subShapeId, float dist, const JPH::RVec3& pt,
                         const JPH::Vec3& nrm) {
      std::uint32_t slotIdx = 0u;
      const Impl::SlotEntry* slot = impl_->tryResolveJoltBody(bid, &slotIdx);
      if (slot == nullptr) return;
      PhysicsQueryHit h{};
      h.queryIndex = qIdx;
      h.flags = slot->isTrigger ? 1u : 0u;
      h.body = BodyHandle{impl_->worldId, slotIdx, slot->generation};
      h.entity = slot->entity;
      h.colliderId = slot->colliderId;
      h.tagId = slot->tagId;
      h.subShapeId = subShapeId;
      h.distance = dist;
      h.point = {static_cast<float>(pt.GetX()), static_cast<float>(pt.GetY()), static_cast<float>(pt.GetZ())};
      h.normal = {nrm.GetX(), nrm.GetY(), nrm.GetZ()};
      impl_->scratchSingleQueryHits.push_back(h);
    };

    if (q.kind == PhysicsQueryKind::Raycast) {
      std::array<float, 3> dirNorm{};
      (void)tryNormalizeVec3(q.direction, dirNorm);
      const JPH::RRayCast ray(
          JPH::RVec3(q.origin[0], q.origin[1], q.origin[2]),
          JPH::Vec3(dirNorm[0] * q.maxDistance, dirNorm[1] * q.maxDistance, dirNorm[2] * q.maxDistance));
      JPH::RayCastSettings settings{};
      settings.SetBackFaceMode(ignoreBackfaces ? JPH::EBackFaceMode::IgnoreBackFaces
                                               : JPH::EBackFaceMode::CollideWithBackFaces);
      settings.mTreatConvexAsSolid = true;

      // Always collect all hits so equidistant tie-breaking is 100% deterministic even for ClosestOnly.
      JPH::AllHitCollisionCollector<JPH::CastRayCollector> collector;
      npq.CastRay(ray, settings, collector, {}, {}, bodyFilter);

      for (const JPH::RayCastResult& r : collector.mHits) {
        const JPH::RVec3 pt = ray.GetPointOnRay(r.mFraction);
        JPH::Vec3 normal = JPH::Vec3::sZero();
        {
          JPH::BodyLockRead lock(lockIf, r.mBodyID);
          if (lock.Succeeded()) normal = lock.GetBody().GetWorldSpaceSurfaceNormal(r.mSubShapeID2, pt);
        }
        appendHit(r.mBodyID, r.mSubShapeID2.GetValue(), r.mFraction * q.maxDistance, pt, normal);
      }
    } else if (q.kind == PhysicsQueryKind::OverlapSphere || q.kind == PhysicsQueryKind::OverlapBox ||
               q.kind == PhysicsQueryKind::OverlapCapsule) {
      const ShapeKind sk = (q.kind == PhysicsQueryKind::OverlapSphere)
                               ? ShapeKind::Sphere
                               : (q.kind == PhysicsQueryKind::OverlapBox ? ShapeKind::Box : ShapeKind::Capsule);
      const JPH::ShapeSettings::ShapeResult shapeRes = createJoltShape(sk, q.shapeParams);
      if (shapeRes.HasError()) {
        return Result<std::uint32_t, PhysicsError>::Err(
            PhysicsError{PhysicsErrorCode::SimulationError,
                         std::string("Overlap query shape creation failed: ") + shapeRes.GetError().c_str()});
      }
      std::array<float, 4> normQ{};
      (void)tryNormalizeQuat(q.rotation, normQ);
      const JPH::RVec3 origin(q.origin[0], q.origin[1], q.origin[2]);
      const JPH::RMat44 xform =
          JPH::RMat44::sRotationTranslation(JPH::Quat(normQ[0], normQ[1], normQ[2], normQ[3]), origin);
      JPH::CollideShapeSettings settings{};
      settings.mActiveEdgeMode = JPH::EActiveEdgeMode::CollideWithAll;
      settings.mBackFaceMode = ignoreBackfaces ? JPH::EBackFaceMode::IgnoreBackFaces
                                               : JPH::EBackFaceMode::CollideWithBackFaces;

      JPH::AllHitCollisionCollector<JPH::CollideShapeCollector> collector;
      npq.CollideShape(shapeRes.Get().GetPtr(), JPH::Vec3::sOne(), xform, settings, origin, collector, {}, {},
                       bodyFilter);
      for (const JPH::CollideShapeResult& r : collector.mHits) {
        const JPH::RVec3 pt = origin + r.mContactPointOn2;
        const JPH::Vec3 nrm = (-r.mPenetrationAxis).NormalizedOr(JPH::Vec3::sZero());
        appendHit(r.mBodyID2, r.mSubShapeID2.GetValue(), 0.0f, pt, nrm);
      }
    } else {
      const ShapeKind sk = (q.kind == PhysicsQueryKind::ShapeCastSphere)
                               ? ShapeKind::Sphere
                               : (q.kind == PhysicsQueryKind::ShapeCastBox ? ShapeKind::Box : ShapeKind::Capsule);
      const JPH::ShapeSettings::ShapeResult shapeRes = createJoltShape(sk, q.shapeParams);
      if (shapeRes.HasError()) {
        return Result<std::uint32_t, PhysicsError>::Err(
            PhysicsError{PhysicsErrorCode::SimulationError,
                         std::string("ShapeCast query shape creation failed: ") + shapeRes.GetError().c_str()});
      }
      std::array<float, 3> dirNorm{};
      (void)tryNormalizeVec3(q.direction, dirNorm);
      std::array<float, 4> normQ{};
      (void)tryNormalizeQuat(q.rotation, normQ);
      const JPH::RVec3 origin(q.origin[0], q.origin[1], q.origin[2]);
      const JPH::RMat44 startXform =
          JPH::RMat44::sRotationTranslation(JPH::Quat(normQ[0], normQ[1], normQ[2], normQ[3]), origin);
      const JPH::Vec3 sweep(dirNorm[0] * q.maxDistance, dirNorm[1] * q.maxDistance, dirNorm[2] * q.maxDistance);
      const JPH::RShapeCast shapeCast =
          JPH::RShapeCast::sFromWorldTransform(shapeRes.Get().GetPtr(), JPH::Vec3::sOne(), startXform, sweep);
      JPH::ShapeCastSettings settings{};
      settings.SetBackFaceMode(ignoreBackfaces ? JPH::EBackFaceMode::IgnoreBackFaces
                                               : JPH::EBackFaceMode::CollideWithBackFaces);
      settings.mReturnDeepestPoint = true;

      JPH::AllHitCollisionCollector<JPH::CastShapeCollector> collector;
      npq.CastShape(shapeCast, settings, origin, collector, {}, {}, bodyFilter);
      for (const JPH::ShapeCastResult& r : collector.mHits) {
        const JPH::RVec3 pt = origin + r.mContactPointOn2;
        const JPH::Vec3 nrm = (-r.mPenetrationAxis).NormalizedOr(JPH::Vec3::sZero());
        appendHit(r.mBodyID2, r.mSubShapeID2.GetValue(), r.mFraction * q.maxDistance, pt, nrm);
      }
    }

    // Deterministic sort + deduplicate identical (body, subShape) overlap reports + apply ClosestOnly / maxHits.
    auto& hits = impl_->scratchSingleQueryHits;
    std::sort(hits.begin(), hits.end(), queryHitLess);
    if (q.kind == PhysicsQueryKind::OverlapSphere || q.kind == PhysicsQueryKind::OverlapBox ||
        q.kind == PhysicsQueryKind::OverlapCapsule) {
      hits.erase(std::unique(hits.begin(), hits.end(),
                             [](const PhysicsQueryHit& a, const PhysicsQueryHit& b) {
                               return a.body == b.body && a.subShapeId == b.subShapeId;
                             }),
                 hits.end());
    }
    if (closestOnly && hits.size() > 1u) {
      hits.resize(1u);
    } else if (q.maxHits > 0u && hits.size() > q.maxHits) {
      hits.resize(q.maxHits);
    }

    const std::uint32_t offset = static_cast<std::uint32_t>(impl_->scratchAllQueryHits.size());
    const std::uint32_t count = static_cast<std::uint32_t>(hits.size());
    impl_->scratchQueryRanges[qIdx] = PhysicsQueryRange{offset, count};
    impl_->scratchAllQueryHits.insert(impl_->scratchAllQueryHits.end(), hits.begin(), hits.end());
  }

  const std::uint32_t required = static_cast<std::uint32_t>(impl_->scratchAllQueryHits.size());
  if (outRequiredHits != nullptr) *outRequiredHits = required;
  if (!outRanges.empty()) {
    std::copy_n(impl_->scratchQueryRanges.data(), queries.size(), outRanges.data());
  }
  if (required == 0u) return Result<std::uint32_t, PhysicsError>::Ok(0u);
  if (outHits.size() < required) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::BufferTooSmall,
                     "Output hit buffer capacity is smaller than required spatial query hit count."});
  }
  std::copy_n(impl_->scratchAllQueryHits.data(), required, outHits.data());
  return Result<std::uint32_t, PhysicsError>::Ok(required);
#endif
}

Result<CharacterHandle, PhysicsError> PhysicsWorld::createCharacter(const CharacterCreateDesc& desc) {
  using R = Result<CharacterHandle, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)desc;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "createCharacter must be called on the owner thread."});
  }
  if (auto valid = detail::validateCharacterCreateDesc(desc); valid.isErr()) {
    return R::Err(valid.error());
  }

  const bool enableInnerBody = (desc.flags & toMask(CharacterCreateFlags::EnableInnerBody)) != 0u;
  if (enableInnerBody && impl_->liveCount >= impl_->config.maxBodies) {
    return R::Err(PhysicsError{PhysicsErrorCode::CapacityExceeded,
                               "PhysicsWorld maxBodies capacity exceeded for character inner body proxy."});
  }

  auto shapesRes = detail::createFeetAnchoredCapsuleShapes(desc.radius, desc.height);
  if (shapesRes.isErr()) return R::Err(shapesRes.error());

  std::array<float, 4> normQ{};
  (void)tryNormalizeQuat(desc.rotation, normQ);

  JPH::Ref<JPH::CharacterVirtualSettings> settings = new JPH::CharacterVirtualSettings();
  settings->mID = JPH::CharacterID(++impl_->nextCharacterId);
  settings->mUp = JPH::Vec3::sAxisY();
  settings->mSupportingVolume = JPH::Plane(JPH::Vec3::sAxisY(), -desc.radius);
  settings->mMaxSlopeAngle = desc.maxSlopeRadians;
  settings->mEnhancedInternalEdgeRemoval =
      (desc.flags & toMask(CharacterCreateFlags::EnhancedInternalEdgeRemoval)) != 0u;
  settings->mShape = shapesRes.value().outerShape;
  settings->mMass = desc.mass;
  settings->mMaxStrength = desc.maxStrength;
  settings->mCharacterPadding = desc.characterPadding;
  settings->mPredictiveContactDistance = desc.predictiveContactDistance;
  settings->mPenetrationRecoverySpeed = desc.penetrationRecoverySpeed;
  if (enableInnerBody) {
    settings->mInnerBodyShape = shapesRes.value().innerShape;
    settings->mInnerBodyLayer = layers::kMoving;
  }

  JPH::Ref<JPH::CharacterVirtual> cv = new JPH::CharacterVirtual(
      settings.GetPtr(), JPH::RVec3(desc.position[0], desc.position[1], desc.position[2]),
      JPH::Quat(normQ[0], normQ[1], normQ[2], normQ[3]), /*inUserData=*/0u, impl_->physicsSystem.get());
  if (enableInnerBody && cv->GetInnerBodyID().IsInvalid()) {
    return R::Err(PhysicsError{PhysicsErrorCode::CapacityExceeded,
                               "Jolt failed to allocate inner rigid body for CharacterVirtual."});
  }

  const std::uint32_t cSlotIdx = impl_->allocateCharacterSlotIndex();
  Impl::CharacterSlotEntry& cs = impl_->characterSlots[cSlotIdx];
  cs.generation = (cs.generation == 0u || cs.generation == 0xFFFFFFFFu) ? 1u : (cs.generation + 1u);
  cs.occupied = true;
  cs.enableInnerBody = enableInnerBody;
  cs.inheritGroundVelocity = (desc.flags & toMask(CharacterCreateFlags::InheritGroundVelocity)) != 0u;
  cs.pushDynamicBodies = (desc.flags & toMask(CharacterCreateFlags::PushDynamicBodies)) != 0u;
  cs.syncTransformToWorld = (desc.flags & toMask(CharacterCreateFlags::SyncTransformToWorld)) != 0u;
  cs.hasPendingControl = false;
  cs.teleportedSinceLastStep = false;
  cs.radius = desc.radius;
  cs.height = desc.height;
  cs.maxSlopeRadians = desc.maxSlopeRadians;
  cs.maxStepHeight = desc.maxStepHeight;
  cs.stickToFloorStepDown = desc.stickToFloorStepDown;
  cs.coyoteTimer = 0.0f;
  cs.jumpBufferTimer = 0.0f;
  cs.layerBits = desc.layerBits;
  cs.collisionMask = desc.collisionMask;
  cs.tagId = desc.tagId;
  cs.colliderId = desc.colliderId;
  cs.entity = desc.entity;
  cs.innerBodyHandle = BodyHandle{};
  cs.character = cv;

  if (enableInnerBody) {
    const JPH::BodyID innerId = cv->GetInnerBodyID();
    JPH::BodyInterface& bi = impl_->physicsSystem->GetBodyInterfaceNoLock();
    // Apply full 32-bit CollisionGroup to the inner kinematic proxy so CCD & queries match character mask cleanly.
    bi.SetCollisionGroup(innerId,
                         JPH::CollisionGroup(impl_->bitmaskGroupFilter.GetPtr(), desc.layerBits, desc.collisionMask));

    const std::uint32_t bSlotIdx = impl_->allocateSlotIndex();
    Impl::SlotEntry& bSlot = impl_->slots[bSlotIdx];
    bSlot.generation = (bSlot.generation == 0u || bSlot.generation == 0xFFFFFFFFu) ? 1u : (bSlot.generation + 1u);
    bSlot.occupied = true;
    bSlot.inBroadPhase = true;
    bSlot.isTrigger = false;
    bSlot.isCharacterInnerProxy = true;
    bSlot.motionType = MotionType::Kinematic;
    bSlot.layerBits = desc.layerBits;
    bSlot.collisionMask = desc.collisionMask;
    bSlot.tagId = desc.tagId;
    bSlot.colliderId = desc.colliderId;
    {
      detail::Fnv1a64 gh;
      gh.updateU8(static_cast<std::uint8_t>(ShapeKind::Capsule));
      gh.updateFloat(desc.radius);
      gh.updateFloat(desc.height);
      gh.updateU32(desc.layerBits);
      gh.updateU32(desc.collisionMask);
      bSlot.geometryHash = gh.value();
    }
    bSlot.entity = desc.entity;
    bSlot.joltId = innerId;
    ++impl_->liveCount;
    impl_->bindJoltIndex(innerId, bSlotIdx);

    cs.innerBodyHandle = BodyHandle{impl_->worldId, bSlotIdx, bSlot.generation};
    cs.identityRawId = innerId.GetIndexAndSequenceNumber();
    impl_->bodyIdIdentityMap[cs.identityRawId] = detail::CachedBodyIdentity{
        cs.innerBodyHandle, desc.entity, desc.tagId, desc.colliderId, /*isTrigger=*/false};
  } else {
    cs.identityRawId = 0x80000000u | cSlotIdx;
    impl_->bodyIdIdentityMap[cs.identityRawId] = detail::CachedBodyIdentity{
        BodyHandle{impl_->worldId, 0x80000000u | cSlotIdx, cs.generation}, desc.entity, desc.tagId, desc.colliderId,
        /*isTrigger=*/false};
  }

  cv->SetCharacterVsCharacterCollision(&impl_->charVsCharCollision);
  impl_->charVsCharCollision.Add(cv.GetPtr());

  // Perform initial contact refresh so initial GroundState is immediately valid before tick 0.
  class InitCharBodyFilter final : public JPH::BodyFilter {
   public:
    InitCharBodyFilter(const Impl* impl, const Impl::CharacterSlotEntry& cs) noexcept : impl_(impl), cs_(cs) {}
    bool ShouldCollide(const JPH::BodyID& inBodyID) const override {
      const Impl::SlotEntry* other = impl_->tryResolveJoltBody(inBodyID);
      if (other == nullptr || !other->inBroadPhase || other->isTrigger || other->isCharacterInnerProxy) return false;
      return ((cs_.layerBits & other->collisionMask) != 0u) && ((other->layerBits & cs_.collisionMask) != 0u);
    }

   private:
    const Impl* impl_;
    const Impl::CharacterSlotEntry& cs_;
  };
  InitCharBodyFilter initFilter(impl_.get(), cs);
  cv->RefreshContacts(impl_->physicsSystem->GetDefaultBroadPhaseLayerFilter(layers::kMoving),
                      impl_->physicsSystem->GetDefaultLayerFilter(layers::kMoving), initFilter, {},
                      *impl_->tempAllocator);
  impl_->snapshotCharacterState(cs, cSlotIdx, {0.0f, 0.0f, 0.0f}, 0u);

  return R::Ok(CharacterHandle{impl_->worldId, cSlotIdx, cs.generation});
#endif
}

Result<bool, PhysicsError> PhysicsWorld::destroyCharacter(CharacterHandle handle) {
  using R = Result<bool, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)handle;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "destroyCharacter must be called on the owner thread."});
  }
  if (!impl_->isValidCharacterHandle(handle)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "CharacterHandle is invalid or already destroyed."});
  }

  Impl::CharacterSlotEntry& cs = impl_->characterSlots[handle.slot];
  impl_->retiredBodyIds.push_back(cs.identityRawId);
  impl_->destroyedBodyIds.push_back(cs.identityRawId);

  if (cs.innerBodyHandle.isValid() && cs.innerBodyHandle.slot < impl_->slots.size()) {
    Impl::SlotEntry& proxy = impl_->slots[cs.innerBodyHandle.slot];
    if (proxy.occupied && proxy.isCharacterInnerProxy) {
      impl_->unbindJoltIndex(proxy.joltId, cs.innerBodyHandle.slot);
      proxy.inBroadPhase = false;
      proxy.occupied = false;
      proxy.isCharacterInnerProxy = false;
      proxy.joltId = JPH::BodyID();
      impl_->freeSlots.push_back(cs.innerBodyHandle.slot);
      if (impl_->liveCount > 0u) --impl_->liveCount;
    }
  }

  impl_->charVsCharCollision.Remove(cs.character.GetPtr());
  cs.character->SetListener(nullptr);
  cs.character->SetCharacterVsCharacterCollision(nullptr);
  cs.character = nullptr;  // Destroys inner rigid body in Jolt PhysicsSystem automatically.
  cs.innerBodyHandle = BodyHandle{};
  cs.occupied = false;
  cs.hasPendingControl = false;
  impl_->freeCharacterSlots.push_back(handle.slot);

  impl_->lastCharacterStates.erase(
      std::remove_if(impl_->lastCharacterStates.begin(), impl_->lastCharacterStates.end(),
                     [&](const CharacterState& st) { return st.character == handle; }),
      impl_->lastCharacterStates.end());
  return R::Ok(true);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::setCharacterControls(
    std::span<const CharacterControlInput> controls,
    std::uint32_t* outFailedIndex) {
  if (outFailedIndex != nullptr) *outFailedIndex = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)controls;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "setCharacterControls must be called on the owner thread."});
  }
  // Atomic pre-validation pass.
  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(controls.size()); ++i) {
    if (auto v = detail::validateCharacterControlInput(controls[i]); v.isErr()) {
      if (outFailedIndex != nullptr) *outFailedIndex = i;
      return Result<std::uint32_t, PhysicsError>::Err(v.error());
    }
    if (!impl_->isValidCharacterHandle(controls[i].character)) {
      if (outFailedIndex != nullptr) *outFailedIndex = i;
      return Result<std::uint32_t, PhysicsError>::Err(
          PhysicsError{PhysicsErrorCode::NotFound, "CharacterControlInput target handle is invalid or destroyed."});
    }
  }
  // Apply batch.
  for (const CharacterControlInput& ctrl : controls) {
    Impl::CharacterSlotEntry& cs = impl_->characterSlots[ctrl.character.slot];
    cs.pendingControl = ctrl;
    cs.hasPendingControl = true;
  }
  return Result<std::uint32_t, PhysicsError>::Ok(static_cast<std::uint32_t>(controls.size()));
#endif
}

Result<bool, PhysicsError> PhysicsWorld::teleportCharacter(const CharacterTeleportDesc& teleport) {
  using R = Result<bool, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)teleport;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "teleportCharacter must be called on the owner thread."});
  }
  if (auto v = detail::validateCharacterTeleportDesc(teleport); v.isErr()) {
    return R::Err(v.error());
  }
  if (!impl_->isValidCharacterHandle(teleport.character)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "CharacterTeleportDesc handle is invalid or destroyed."});
  }

  Impl::CharacterSlotEntry& cs = impl_->characterSlots[teleport.character.slot];
  JPH::CharacterVirtual& cv = *cs.character;
  cv.SetPosition(JPH::RVec3(teleport.position[0], teleport.position[1], teleport.position[2]));
  if ((teleport.flags & toMask(CharacterTeleportFlags::ApplyRotation)) != 0u) {
    std::array<float, 4> nq{};
    if (tryNormalizeQuat(teleport.rotation, nq)) {
      cv.SetRotation(JPH::Quat(nq[0], nq[1], nq[2], nq[3]));
    }
  }
  if ((teleport.flags & toMask(CharacterTeleportFlags::ClearVelocity)) != 0u) {
    cv.SetLinearVelocity(JPH::Vec3::sZero());
  } else {
    cv.SetLinearVelocity(JPH::Vec3(teleport.linearVelocity[0], teleport.linearVelocity[1], teleport.linearVelocity[2]));
  }
  if ((teleport.flags & toMask(CharacterTeleportFlags::ResetTimers)) != 0u) {
    cs.coyoteTimer = 0.0f;
    cs.jumpBufferTimer = 0.0f;
  }
  cs.teleportedSinceLastStep = true;

  class TeleportBodyFilter final : public JPH::BodyFilter {
   public:
    TeleportBodyFilter(const Impl* impl, const Impl::CharacterSlotEntry& cs) noexcept : impl_(impl), cs_(cs) {}
    bool ShouldCollide(const JPH::BodyID& inBodyID) const override {
      const Impl::SlotEntry* other = impl_->tryResolveJoltBody(inBodyID);
      if (other == nullptr || !other->inBroadPhase || other->isTrigger || other->isCharacterInnerProxy) return false;
      return ((cs_.layerBits & other->collisionMask) != 0u) && ((other->layerBits & cs_.collisionMask) != 0u);
    }

   private:
    const Impl* impl_;
    const Impl::CharacterSlotEntry& cs_;
  };
  TeleportBodyFilter filter(impl_.get(), cs);
  cv.RefreshContacts(impl_->physicsSystem->GetDefaultBroadPhaseLayerFilter(layers::kMoving),
                     impl_->physicsSystem->GetDefaultLayerFilter(layers::kMoving), filter, {}, *impl_->tempAllocator);
  impl_->snapshotCharacterState(cs, teleport.character.slot, {0.0f, 0.0f, 0.0f},
                                toMask(CharacterStateFlags::Teleported));

  // Refresh latestState entry inside lastCharacterStates if already present.
  bool updated = false;
  for (CharacterState& st : impl_->lastCharacterStates) {
    if (st.character == teleport.character) {
      st = cs.latestState;
      updated = true;
      break;
    }
  }
  if (!updated) {
    impl_->lastCharacterStates.push_back(cs.latestState);
    std::sort(impl_->lastCharacterStates.begin(), impl_->lastCharacterStates.end(),
              [](const CharacterState& a, const CharacterState& b) {
                return std::tie(a.character.slot, a.character.generation) <
                       std::tie(b.character.slot, b.character.generation);
              });
  }
  return R::Ok(true);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::readCharacterStates(
    std::span<CharacterState> outStates,
    std::uint32_t* outRequired) const {
  if (outRequired != nullptr) *outRequired = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)outStates;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "readCharacterStates must be called on the owner thread."});
  }

  // Return all currently live characters in ascending slot order (always readable even before first step).
  std::uint32_t required = 0u;
  for (const Impl::CharacterSlotEntry& cs : impl_->characterSlots) {
    if (cs.occupied && cs.character != nullptr) ++required;
  }
  if (outRequired != nullptr) *outRequired = required;
  if (required == 0u) return Result<std::uint32_t, PhysicsError>::Ok(0u);
  if (outStates.size() < required) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::BufferTooSmall,
                     "Output character state buffer capacity is smaller than required live character count."});
  }
  std::uint32_t dst = 0u;
  for (const Impl::CharacterSlotEntry& cs : impl_->characterSlots) {
    if (!cs.occupied || cs.character == nullptr) continue;
    outStates[dst++] = cs.latestState;
  }
  return Result<std::uint32_t, PhysicsError>::Ok(required);
#endif
}

Result<JointHandle, PhysicsError> PhysicsWorld::createJoint(const JointCreateDesc& desc) {
  using R = Result<JointHandle, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)desc;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "createJoint must be called on the owner thread."});
  }
  if (auto valid = detail::validateJointCreateDesc(desc); valid.isErr()) {
    return R::Err(valid.error());
  }

  if (!desc.bodyB.isValid() || !impl_->isValidHandle(desc.bodyB)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "Joint bodyB handle is invalid or not found."});
  }
  const bool bodyAIsWorld = !desc.bodyA.isValid();
  if (!bodyAIsWorld && !impl_->isValidHandle(desc.bodyA)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "Joint bodyA handle is invalid or not found."});
  }
  if (!bodyAIsWorld && desc.bodyA == desc.bodyB) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Joint bodyA and bodyB must be distinct bodies."});
  }

  const Impl::SlotEntry& slotB = impl_->slots[desc.bodyB.slot];
  const bool bodyBDynamic = (slotB.motionType == MotionType::Dynamic);
  const bool bodyADynamic = !bodyAIsWorld && (impl_->slots[desc.bodyA.slot].motionType == MotionType::Dynamic);
  if (!bodyADynamic && !bodyBDynamic) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused,
                               "Joint requires at least one Dynamic rigid body (Static/Kinematic/World pairs refused)."});
  }

  const JPH::BodyLockInterface& lockIf = impl_->physicsSystem->GetBodyLockInterfaceNoLock();
  JPH::Body* jBodyB = lockIf.TryGetBody(slotB.joltId);
  if (jBodyB == nullptr) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "Joint bodyB native Jolt body not found."});
  }
  JPH::Body* jBodyA = &JPH::Body::sFixedToWorld;
  EntityRef entityA{};
  if (!bodyAIsWorld) {
    const Impl::SlotEntry& slotA = impl_->slots[desc.bodyA.slot];
    jBodyA = lockIf.TryGetBody(slotA.joltId);
    if (jBodyA == nullptr) {
      return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "Joint bodyA native Jolt body not found."});
    }
    entityA = slotA.entity;
  }

  const std::uint32_t priority = impl_->nextConstraintPriority++;
  auto cRes = detail::createJoltTwoBodyConstraint(desc, *jBodyA, bodyAIsWorld, *jBodyB, priority);
  if (cRes.isErr()) return R::Err(cRes.error());

  const std::uint32_t jSlotIdx = impl_->allocateJointSlotIndex();
  Impl::JointSlotEntry& js = impl_->jointSlots[jSlotIdx];
  js.generation = (js.generation == 0u || js.generation == 0xFFFFFFFFu) ? 1u : (js.generation + 1u);
  js.occupied = true;
  js.broken = false;
  js.kind = desc.kind;
  js.bodyA = bodyAIsWorld ? BodyHandle{} : desc.bodyA;
  js.bodyB = desc.bodyB;
  js.entityA = entityA;
  js.entityB = slotB.entity;
  js.tagId = desc.tagId;
  js.breakForce = desc.breakForce;
  js.breakTorque = desc.breakTorque;
  js.constraint = cRes.value();

  const bool enabled = (desc.flags & toMask(JointCreateFlags::Enabled)) != 0u;
  js.configDisablesCollision =
      !bodyAIsWorld && ((desc.flags & toMask(JointCreateFlags::DisableConnectedCollision)) != 0u);
  js.disabledPairKey =
      bodyAIsWorld ? 0u
                   : detail::makeBodyPairKey(impl_->slots[desc.bodyA.slot].joltId.GetIndexAndSequenceNumber(),
                                             slotB.joltId.GetIndexAndSequenceNumber());
  {
    detail::Fnv1a64 bh;
    bh.updateU32(static_cast<std::uint32_t>(desc.kind));
    bh.updateU32(static_cast<std::uint32_t>(desc.space));
    bh.updateU32(desc.flags);
    bh.updateU8(bodyAIsWorld ? 1u : 0u);
    if (!bodyAIsWorld) {
      bh.updateU32(desc.bodyA.slot);
      bh.updateU32(desc.bodyA.generation);
    }
    bh.updateU32(desc.bodyB.slot);
    bh.updateU32(desc.bodyB.generation);
    bh.updateFloat3(desc.anchorA);
    bh.updateFloat3(desc.anchorB);
    bh.updateFloat3(desc.axisA);
    bh.updateFloat3(desc.normalA);
    bh.updateFloat3(desc.axisB);
    bh.updateFloat3(desc.normalB);
    for (float v : desc.limitsMin) bh.updateFloat(v);
    for (float v : desc.limitsMax) bh.updateFloat(v);
    bh.updateU32(static_cast<std::uint32_t>(desc.springMode));
    bh.updateFloat3(desc.springFrequency);
    bh.updateFloat3(desc.springDamping);
    for (float v : desc.maxFriction) bh.updateFloat(v);
    bh.updateFloat(desc.motorFrequency);
    bh.updateFloat(desc.motorDamping);
    bh.updateFloat(desc.motorMaxForce);
    bh.updateFloat(desc.motorMaxTorque);
    bh.updateFloat(desc.breakForce);
    bh.updateFloat(desc.breakTorque);
    js.bindingHash = bh.value();
  }
  js.activeDisabledPair = false;
  if (js.configDisablesCollision && enabled) {
    impl_->contactListener.addDisabledBodyPair(js.disabledPairKey);
    js.activeDisabledPair = true;
  }

  impl_->physicsSystem->AddConstraint(js.constraint.GetPtr());

  const JointHandle minted{impl_->worldId, jSlotIdx, js.generation};
  js.latestState = JointState{};
  js.latestState.joint = minted;
  js.latestState.kind = js.kind;
  js.latestState.tagId = js.tagId;
  js.latestState.bodyA = js.bodyA;
  js.latestState.bodyB = js.bodyB;
  js.latestState.entityA = js.entityA;
  js.latestState.entityB = js.entityB;
  // Populate initial distance/angle/enabled flags immediately so state is valid before tick 0.
  bool dummyBroken = false;
  (void)detail::evaluateJoltJointStateAndBreak(*js.constraint, js.kind, /*fixedDt=*/0.0f, 0.0f, 0.0f, dummyBroken,
                                               js.latestState);
  impl_->wakeJointBodies(js);
  return R::Ok(minted);
#endif
}

Result<bool, PhysicsError> PhysicsWorld::destroyJoint(JointHandle handle) {
  using R = Result<bool, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)handle;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "destroyJoint must be called on the owner thread."});
  }
  if (!impl_->isValidJointHandle(handle)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "Joint handle not found or stale."});
  }
  impl_->releaseJointSlot(handle.slot);
  return R::Ok(true);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::setJointControls(
    std::span<const JointControlInput> controls,
    std::uint32_t* outFailedIndex) {
  if (outFailedIndex != nullptr) *outFailedIndex = 0u;
  using R = Result<std::uint32_t, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)controls;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "setJointControls must be called on the owner thread."});
  }
  if (controls.empty()) return R::Ok(0u);

  // Atomic Phase 1: Validate every control command before mutating any constraint.
  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(controls.size()); ++i) {
    const JointControlInput& c = controls[i];
    if (!impl_->isValidJointHandle(c.joint)) {
      if (outFailedIndex != nullptr) *outFailedIndex = i;
      return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "Joint control references unknown or stale handle."});
    }
    const Impl::JointSlotEntry& js = impl_->jointSlots[c.joint.slot];
    if (auto valid = detail::validateJointControlInput(c, js.kind); valid.isErr()) {
      if (outFailedIndex != nullptr) *outFailedIndex = i;
      return R::Err(valid.error());
    }
  }

  // Atomic Phase 2: Apply validated controls.
  for (const JointControlInput& c : controls) {
    Impl::JointSlotEntry& js = impl_->jointSlots[c.joint.slot];
    detail::applyJoltJointControl(*js.constraint, js.kind, c);
    if ((c.flags & toMask(JointControlFlags::SetEnabled)) != 0u) {
      const bool nowEnabled = (c.flags & toMask(JointControlFlags::EnabledValue)) != 0u;
      if (nowEnabled) {
        js.broken = false;
        if (js.configDisablesCollision && !js.activeDisabledPair) {
          impl_->contactListener.addDisabledBodyPair(js.disabledPairKey);
          js.activeDisabledPair = true;
        }
      } else if (js.activeDisabledPair) {
        impl_->contactListener.removeDisabledBodyPair(js.disabledPairKey);
        js.activeDisabledPair = false;
      }
      if (nowEnabled) {
        js.latestState.flags |= toMask(JointStateFlags::Enabled);
        js.latestState.flags &= ~(toMask(JointStateFlags::Broken) | toMask(JointStateFlags::JustBroke));
      } else {
        js.latestState.flags &= ~toMask(JointStateFlags::Enabled);
      }
    }
    if ((c.flags & toMask(JointControlFlags::WakeBodies)) != 0u ||
        (c.flags & toMask(JointControlFlags::SetMotor)) != 0u ||
        (c.flags & toMask(JointControlFlags::SetLimits)) != 0u) {
      impl_->wakeJointBodies(js);
    }
  }
  return R::Ok(static_cast<std::uint32_t>(controls.size()));
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::readJointStates(
    std::span<JointState> outStates,
    std::uint32_t* outRequired) const {
  if (outRequired != nullptr) *outRequired = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)outStates;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "readJointStates must be called on the owner thread."});
  }

  std::uint32_t required = 0u;
  for (const Impl::JointSlotEntry& js : impl_->jointSlots) {
    if (js.occupied && js.constraint != nullptr) ++required;
  }
  if (outRequired != nullptr) *outRequired = required;
  if (required == 0u) return Result<std::uint32_t, PhysicsError>::Ok(0u);
  if (outStates.size() < required) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::BufferTooSmall,
                     "Output joint state buffer capacity is smaller than required live joint count."});
  }
  std::uint32_t dst = 0u;
  for (const Impl::JointSlotEntry& js : impl_->jointSlots) {
    if (!js.occupied || js.constraint == nullptr) continue;
    outStates[dst++] = js.latestState;
  }
  return Result<std::uint32_t, PhysicsError>::Ok(required);
#endif
}

Result<RagdollHandle, PhysicsError> PhysicsWorld::createRagdoll(const RagdollCreateDesc& desc) {
  using R = Result<RagdollHandle, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)desc;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "createRagdoll must be called on the owner thread."});
  }
  if (auto valid = detail::validateRagdollCreateDesc(desc); valid.isErr()) {
    return R::Err(valid.error());
  }
  const std::uint32_t partCount = static_cast<std::uint32_t>(desc.parts.size());
  if (impl_->liveCount + partCount > impl_->config.maxBodies) {
    return R::Err(PhysicsError{PhysicsErrorCode::CapacityExceeded,
                               "PhysicsWorld maxBodies capacity exceeded for ragdoll limbs."});
  }

  const std::uint32_t basePrio = impl_->nextConstraintPriority;
  auto settingsRes = detail::buildJoltRagdollSettings(desc, layers::kMoving, impl_->bitmaskGroupFilter.GetPtr(),
                                                      basePrio);
  if (settingsRes.isErr()) return R::Err(settingsRes.error());
  impl_->nextConstraintPriority += partCount;

  JPH::Ref<JPH::Ragdoll> ragdoll = settingsRes.value()->CreateRagdoll(0u, 0u, impl_->physicsSystem.get());
  if (ragdoll == nullptr) {
    return R::Err(PhysicsError{PhysicsErrorCode::CapacityExceeded,
                               "Jolt RagdollSettings::CreateRagdoll failed (body capacity exhausted)."});
  }

  const std::uint32_t rSlotIdx = impl_->allocateRagdollSlotIndex();
  Impl::RagdollSlotEntry& rs = impl_->ragdollSlots[rSlotIdx];
  rs.generation = (rs.generation == 0u || rs.generation == 0xFFFFFFFFu) ? 1u : (rs.generation + 1u);
  rs.occupied = true;
  rs.inPhysicsSystem = false;
  rs.hasPendingControl = false;
  rs.mode = desc.initialMode;
  rs.tagId = desc.tagId;
  rs.partCount = partCount;
  rs.partBodySlots.clear();
  rs.partBodySlots.reserve(partCount);
  rs.partEntities.clear();
  rs.partEntities.reserve(partCount);
  rs.disabledPairKeys.clear();
  rs.targetPoses.clear();
  rs.targetPoses.reserve(partCount);
  rs.ragdoll = ragdoll;

  JPH::BodyInterface& bi = impl_->physicsSystem->GetBodyInterfaceNoLock();
  const MotionType initMotion = (desc.initialMode == RagdollMode::Kinematic) ? MotionType::Kinematic
                                                                             : MotionType::Dynamic;
  const bool activeInSystem = (desc.initialMode != RagdollMode::Disabled);

  // Restore 32-bit BitmaskGroupFilter overwritten by CreateRagdoll() and register each limb slot (ADR 0393 D1).
  for (std::uint32_t i = 0u; i < partCount; ++i) {
    const RagdollPartDesc& pd = desc.parts[i];
    const JPH::BodyID bid = ragdoll->GetBodyID(static_cast<int>(i));
    bi.SetCollisionGroup(bid, JPH::CollisionGroup(impl_->bitmaskGroupFilter.GetPtr(), pd.layerBits, pd.collisionMask));

    const std::uint32_t bSlotIdx = impl_->allocateSlotIndex();
    Impl::SlotEntry& bSlot = impl_->slots[bSlotIdx];
    bSlot.generation = (bSlot.generation == 0u || bSlot.generation == 0xFFFFFFFFu) ? 1u : (bSlot.generation + 1u);
    bSlot.occupied = true;
    bSlot.inBroadPhase = activeInSystem;
    bSlot.isTrigger = false;
    bSlot.isCharacterInnerProxy = false;
    bSlot.isRagdollPart = true;
    bSlot.motionType = initMotion;
    bSlot.layerBits = pd.layerBits;
    bSlot.collisionMask = pd.collisionMask;
    bSlot.tagId = desc.tagId;
    bSlot.colliderId = i;
    {
      detail::Fnv1a64 gh;
      gh.updateU8(static_cast<std::uint8_t>(pd.shapeKind));
      gh.updateFloat3(pd.shapeParams);
      gh.updateU32(pd.layerBits);
      gh.updateU32(pd.collisionMask);
      gh.updateFloat(pd.mass);
      gh.updateFloat(pd.friction);
      gh.updateFloat(pd.restitution);
      gh.updateFloat(pd.linearDamping);
      gh.updateFloat(pd.angularDamping);
      bSlot.geometryHash = gh.value();
    }
    bSlot.entity = pd.entity;
    bSlot.joltId = bid;
    ++impl_->liveCount;
    impl_->bindJoltIndex(bid, bSlotIdx);

    const BodyHandle limbHandle{impl_->worldId, bSlotIdx, bSlot.generation};
    impl_->bodyIdIdentityMap[bid.GetIndexAndSequenceNumber()] =
        detail::CachedBodyIdentity{limbHandle, pd.entity, desc.tagId, i, /*isTrigger=*/false};

    rs.partBodySlots.push_back(bSlotIdx);
    rs.partEntities.push_back(pd.entity);
    std::array<float, 4> nq{};
    (void)tryNormalizeQuat(pd.rotation, nq);
    rs.targetPoses.push_back(RagdollPartPose{pd.position, nq});
  }
  {
    detail::Fnv1a64 rh;
    rh.updateU32(partCount);
    rh.updateU32(desc.flags);
    for (std::uint32_t i = 0u; i < partCount; ++i) {
      const RagdollPartDesc& pd = desc.parts[i];
      rh.updateU32(rs.partBodySlots[i]);
      rh.updateI32(pd.parentIndex);
      rh.updateU32(static_cast<std::uint32_t>(pd.jointKind));
      rh.updateFloat3({pd.jointPosition[0] - pd.position[0], pd.jointPosition[1] - pd.position[1],
                       pd.jointPosition[2] - pd.position[2]});
      rh.updateFloat3(pd.jointTwistAxis);
      rh.updateFloat3(pd.jointPlaneAxis);
      rh.updateFloat(pd.twistMinRadians);
      rh.updateFloat(pd.twistMaxRadians);
      rh.updateFloat(pd.normalHalfConeRadians);
      rh.updateFloat(pd.planeHalfConeRadians);
      rh.updateFloat(pd.motorFrequency);
      rh.updateFloat(pd.motorDamping);
      rh.updateFloat(pd.motorMaxTorque);
    }
    rs.structureHash = rh.value();
  }

  // Register self-collision suppression pairs via P1ContactListener without breaking BitmaskGroupFilter.
  const bool disableAllSelf = (desc.flags & toMask(RagdollCreateFlags::DisableAllSelfCollision)) != 0u;
  const bool disableParentChild = (desc.flags & toMask(RagdollCreateFlags::DisableParentChildCollision)) != 0u;
  if (disableAllSelf) {
    for (std::uint32_t a = 0u; a < partCount; ++a) {
      const std::uint32_t idA = ragdoll->GetBodyID(static_cast<int>(a)).GetIndexAndSequenceNumber();
      for (std::uint32_t b = a + 1u; b < partCount; ++b) {
        const std::uint64_t pk =
            detail::makeBodyPairKey(idA, ragdoll->GetBodyID(static_cast<int>(b)).GetIndexAndSequenceNumber());
        impl_->contactListener.addDisabledBodyPair(pk);
        rs.disabledPairKeys.push_back(pk);
      }
    }
  } else if (disableParentChild) {
    for (std::uint32_t i = 1u; i < partCount; ++i) {
      const int pIdx = desc.parts[i].parentIndex;
      if (pIdx < 0) continue;
      const std::uint64_t pk = detail::makeBodyPairKey(
          ragdoll->GetBodyID(pIdx).GetIndexAndSequenceNumber(),
          ragdoll->GetBodyID(static_cast<int>(i)).GetIndexAndSequenceNumber());
      impl_->contactListener.addDisabledBodyPair(pk);
      rs.disabledPairKeys.push_back(pk);
    }
  }

  if (activeInSystem) {
    ragdoll->AddToPhysicsSystem(JPH::EActivation::Activate, /*inLockBodies=*/false);
    rs.inPhysicsSystem = true;
    if (desc.initialMode == RagdollMode::Powered) {
      RagdollControlInput initMotor{};
      initMotor.flags = toMask(RagdollControlFlags::DriveMotors);
      detail::applyJoltRagdollModeAndPose(*ragdoll, *impl_->physicsSystem, rs.mode, rs.inPhysicsSystem, initMotor,
                                          rs.targetPoses);
    }
  }

  const RagdollHandle minted{impl_->worldId, rSlotIdx, rs.generation};
  detail::snapshotJoltRagdollPoses(*ragdoll, *impl_->physicsSystem, rs.inPhysicsSystem, minted, rs.partEntities,
                                   rs.latestPoses);
  return R::Ok(minted);
#endif
}

Result<bool, PhysicsError> PhysicsWorld::destroyRagdoll(RagdollHandle handle) {
  using R = Result<bool, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)handle;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "destroyRagdoll must be called on the owner thread."});
  }
  if (!impl_->isValidRagdollHandle(handle)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "RagdollHandle is invalid or already destroyed."});
  }
  impl_->releaseRagdollSlot(handle.slot);
  return R::Ok(true);
#endif
}

Result<bool, PhysicsError> PhysicsWorld::setRagdollControl(const RagdollControlInput& control) {
  using R = Result<bool, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)control;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "setRagdollControl must be called on the owner thread."});
  }
  if (!impl_->isValidRagdollHandle(control.ragdoll)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "RagdollHandle is invalid or stale."});
  }
  Impl::RagdollSlotEntry& rs = impl_->ragdollSlots[control.ragdoll.slot];
  if (auto valid = detail::validateRagdollControlInput(control, rs.partCount); valid.isErr()) {
    return R::Err(valid.error());
  }
  rs.pendingControl = control;
  rs.pendingControlPoses.assign(control.targetPoses.begin(), control.targetPoses.end());
  rs.pendingControl.targetPoses = rs.pendingControlPoses;
  rs.hasPendingControl = true;
  // Apply immediate mode/pose teleport so queries & readRagdollPoses before next step reflect Disabled/SetPose.
  if ((control.flags & (toMask(RagdollControlFlags::SetMode) | toMask(RagdollControlFlags::SetPose))) != 0u) {
    RagdollControlInput imm = control;
    imm.flags &= ~toMask(RagdollControlFlags::DriveKinematics);
    detail::applyJoltRagdollModeAndPose(*rs.ragdoll, *impl_->physicsSystem, rs.mode, rs.inPhysicsSystem, imm,
                                        rs.targetPoses);
    impl_->syncRagdollLimbSlots(rs);
    detail::snapshotJoltRagdollPoses(*rs.ragdoll, *impl_->physicsSystem, rs.inPhysicsSystem, control.ragdoll,
                                     rs.partEntities, rs.latestPoses);
    if ((control.flags & toMask(RagdollControlFlags::DriveKinematics)) == 0u) {
      rs.hasPendingControl = false;
    }
  }
  return R::Ok(true);
#endif
}

Result<bool, PhysicsError> PhysicsWorld::addRagdollImpulse(RagdollHandle handle,
                                                           std::int32_t partIndex,
                                                           const std::array<float, 3>& impulse) {
  using R = Result<bool, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)handle;
  (void)partIndex;
  (void)impulse;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "addRagdollImpulse must be called on the owner thread."});
  }
  if (!isFinite3(impulse)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Ragdoll impulse vector must be finite."});
  }
  if (!impl_->isValidRagdollHandle(handle)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "RagdollHandle is invalid or stale."});
  }
  Impl::RagdollSlotEntry& rs = impl_->ragdollSlots[handle.slot];
  if (partIndex < -1 || partIndex >= static_cast<std::int32_t>(rs.partCount)) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "Ragdoll partIndex out of bounds."});
  }
  if (!rs.inPhysicsSystem || rs.mode == RagdollMode::Disabled || rs.mode == RagdollMode::Kinematic) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused,
                               "addRagdollImpulse requires an active Dynamic or Powered ragdoll."});
  }
  const JPH::Vec3 imp(impulse[0], impulse[1], impulse[2]);
  if (partIndex == -1) {
    rs.ragdoll->AddImpulse(imp, /*inLockBodies=*/false);
  } else {
    impl_->physicsSystem->GetBodyInterfaceNoLock().AddImpulse(rs.ragdoll->GetBodyID(partIndex), imp);
  }
  rs.ragdoll->Activate(/*inLockBodies=*/false);
  return R::Ok(true);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::readRagdollPoses(
    RagdollHandle handle,
    std::span<RagdollPartState> outStates,
    std::uint32_t* outRequired) const {
  if (outRequired != nullptr) *outRequired = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)handle;
  (void)outStates;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "readRagdollPoses must be called on the owner thread."});
  }
  if (!impl_->isValidRagdollHandle(handle)) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::NotFound, "RagdollHandle is invalid or stale."});
  }
  const Impl::RagdollSlotEntry& rs = impl_->ragdollSlots[handle.slot];
  const std::uint32_t required = static_cast<std::uint32_t>(rs.latestPoses.size());
  if (outRequired != nullptr) *outRequired = required;
  if (required == 0u) return Result<std::uint32_t, PhysicsError>::Ok(0u);
  if (outStates.size() < required) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::BufferTooSmall,
                     "Output ragdoll pose buffer capacity is smaller than ragdoll part count."});
  }
  std::copy_n(rs.latestPoses.data(), required, outStates.data());
  return Result<std::uint32_t, PhysicsError>::Ok(required);
#endif
}

Result<VehicleHandle, PhysicsError> PhysicsWorld::createVehicle(const VehicleCreateDesc& desc) {
  using R = Result<VehicleHandle, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)desc;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "createVehicle must be called on the owner thread."});
  }
  if (auto valid = detail::validateVehicleCreateDesc(desc); valid.isErr()) {
    return R::Err(valid.error());
  }
  if (!desc.chassisBody.isValid() || !impl_->isValidHandle(desc.chassisBody)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "Vehicle chassisBody handle is invalid or not found."});
  }
  const Impl::SlotEntry& chassisSlot = impl_->slots[desc.chassisBody.slot];
  if (chassisSlot.motionType != MotionType::Dynamic || chassisSlot.isTrigger) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused,
                               "Vehicle chassisBody must be a non-trigger Dynamic rigid body."});
  }
  for (const Impl::VehicleSlotEntry& existing : impl_->vehicleSlots) {
    if (existing.occupied && existing.chassisBody == desc.chassisBody) {
      return R::Err(PhysicsError{PhysicsErrorCode::Refused,
                                 "Chassis body already has an attached VehicleConstraint."});
    }
  }

  JPH::Body* chassisJoltBody = impl_->physicsSystem->GetBodyLockInterfaceNoLock().TryGetBody(chassisSlot.joltId);
  if (chassisJoltBody == nullptr) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "Vehicle chassis native Jolt body not found."});
  }

  auto wheelFilter =
      std::make_unique<Impl::VehicleWheelBodyFilter>(impl_.get(), chassisSlot.joltId, desc.wheelCollisionMask);
  const std::uint32_t priority = impl_->nextConstraintPriority++;
  auto builtRes = detail::buildJoltVehicleConstraint(desc, *chassisJoltBody, layers::kMoving, wheelFilter.get(),
                                                     priority);
  if (builtRes.isErr()) return R::Err(builtRes.error());

  const std::uint32_t vSlotIdx = impl_->allocateVehicleSlotIndex();
  Impl::VehicleSlotEntry& vs = impl_->vehicleSlots[vSlotIdx];
  vs.generation = (vs.generation == 0u || vs.generation == 0xFFFFFFFFu) ? 1u : (vs.generation + 1u);
  vs.occupied = true;
  vs.hasPendingControl = false;
  vs.tagId = desc.tagId;
  vs.chassisBody = desc.chassisBody;
  vs.chassisEntity = chassisSlot.entity;
  vs.wheelCollisionMask = desc.wheelCollisionMask;
  {
    detail::Fnv1a64 vh;
    vh.updateU32(desc.chassisBody.slot);
    vh.updateU32(desc.chassisBody.generation);
    vh.updateU32(desc.flags);
    vh.updateU32(static_cast<std::uint32_t>(desc.collisionTesterKind));
    vh.updateU32(desc.wheelCollisionMask);
    vh.updateFloat3(desc.up);
    vh.updateFloat3(desc.forward);
    vh.updateFloat(desc.maxPitchRollAngleRadians);
    vh.updateFloat(desc.collisionTesterRadius);
    vh.updateFloat(desc.engineMaxTorque);
    vh.updateFloat(desc.engineMinRpm);
    vh.updateFloat(desc.engineMaxRpm);
    vh.updateFloat(desc.engineInertia);
    vh.updateFloat(desc.engineAngularDamping);
    vh.updateU32(static_cast<std::uint32_t>(desc.transmissionMode));
    vh.updateFloat(desc.shiftUpRpm);
    vh.updateFloat(desc.shiftDownRpm);
    vh.updateFloat(desc.clutchStrength);
    vh.updateFloat(desc.switchTime);
    vh.updateFloat(desc.differentialLimitedSlipRatio);
    vh.updateU32(desc.differentialCount);
    for (std::uint32_t d = 0u; d < desc.differentialCount; ++d) {
      const auto& df = desc.differentials[d];
      vh.updateI32(df.leftWheel);
      vh.updateI32(df.rightWheel);
      vh.updateFloat(df.differentialRatio);
      vh.updateFloat(df.leftRightSplit);
      vh.updateFloat(df.limitedSlipRatio);
      vh.updateFloat(df.engineTorqueRatio);
    }
    vh.updateU32(desc.antiRollBarCount);
    for (std::uint32_t a = 0u; a < desc.antiRollBarCount; ++a) {
      const auto& ab = desc.antiRollBars[a];
      vh.updateI32(ab.leftWheel);
      vh.updateI32(ab.rightWheel);
      vh.updateFloat(ab.stiffness);
    }
    vh.updateU32(static_cast<std::uint32_t>(desc.wheels.size()));
    for (const VehicleWheelDesc& wd : desc.wheels) {
      vh.updateFloat3(wd.position);
      vh.updateFloat3(wd.suspensionForcePoint);
      vh.updateFloat3(wd.suspensionDirection);
      vh.updateFloat3(wd.steeringAxis);
      vh.updateFloat3(wd.wheelUp);
      vh.updateFloat3(wd.wheelForward);
      vh.updateFloat(wd.suspensionMinLength);
      vh.updateFloat(wd.suspensionMaxLength);
      vh.updateFloat(wd.suspensionPreloadLength);
      vh.updateFloat(wd.suspensionFrequency);
      vh.updateFloat(wd.suspensionDamping);
      vh.updateFloat(wd.radius);
      vh.updateFloat(wd.width);
      vh.updateFloat(wd.inertia);
      vh.updateFloat(wd.angularDamping);
      vh.updateFloat(wd.maxSteerAngleRadians);
      vh.updateFloat(wd.maxBrakeTorque);
      vh.updateFloat(wd.maxHandBrakeTorque);
      vh.updateFloat(wd.longitudinalFrictionScale);
      vh.updateFloat(wd.lateralFrictionScale);
    }
    vs.configHash = vh.value();
  }
  vs.wheelEntities.clear();
  vs.wheelEntities.reserve(desc.wheels.size());
  for (const VehicleWheelDesc& wd : desc.wheels) vs.wheelEntities.push_back(wd.visualEntity);
  vs.wheelBodyFilter = std::move(wheelFilter);
  vs.collisionTester = builtRes.value().collisionTester;
  vs.constraint = builtRes.value().constraint;

  // Register BOTH as a Jolt constraint and a Jolt physics step listener (ADR 0393 D2).
  impl_->physicsSystem->AddConstraint(vs.constraint.GetPtr());
  impl_->physicsSystem->AddStepListener(vs.constraint.GetPtr());
  impl_->physicsSystem->GetBodyInterfaceNoLock().ActivateBody(chassisSlot.joltId);

  const VehicleHandle minted{impl_->worldId, vSlotIdx, vs.generation};
  const auto resolveContactEntity = [this](JPH::BodyID bid) -> EntityRef {
    const Impl::SlotEntry* s = impl_->tryResolveJoltBody(bid);
    return (s != nullptr) ? s->entity : EntityRef{};
  };
  detail::snapshotJoltVehicleState(*vs.constraint, minted, vs.chassisBody, vs.chassisEntity, vs.tagId, vs.wheelEntities,
                                   resolveContactEntity, vs.latestState, vs.latestWheelStates);
  return R::Ok(minted);
#endif
}

Result<bool, PhysicsError> PhysicsWorld::destroyVehicle(VehicleHandle handle) {
  using R = Result<bool, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)handle;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "destroyVehicle must be called on the owner thread."});
  }
  if (!impl_->isValidVehicleHandle(handle)) {
    return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "VehicleHandle is invalid or already destroyed."});
  }
  impl_->releaseVehicleSlot(handle.slot);
  return R::Ok(true);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::setVehicleControls(
    std::span<const VehicleControlInput> controls,
    std::uint32_t* outFailedIndex) {
  if (outFailedIndex != nullptr) *outFailedIndex = 0u;
  using R = Result<std::uint32_t, PhysicsError>;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)controls;
  return R::Err(PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "setVehicleControls must be called on the owner thread."});
  }
  if (controls.empty()) return R::Ok(0u);

  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(controls.size()); ++i) {
    if (!impl_->isValidVehicleHandle(controls[i].vehicle)) {
      if (outFailedIndex != nullptr) *outFailedIndex = i;
      return R::Err(PhysicsError{PhysicsErrorCode::NotFound, "VehicleControlInput references invalid or stale handle."});
    }
    if (auto valid = detail::validateVehicleControlInput(controls[i]); valid.isErr()) {
      if (outFailedIndex != nullptr) *outFailedIndex = i;
      return R::Err(valid.error());
    }
  }
  for (const VehicleControlInput& c : controls) {
    Impl::VehicleSlotEntry& vs = impl_->vehicleSlots[c.vehicle.slot];
    vs.pendingControl = c;
    vs.hasPendingControl = true;
  }
  return R::Ok(static_cast<std::uint32_t>(controls.size()));
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::readVehicleStates(
    std::span<VehicleState> outStates,
    std::uint32_t* outRequired) const {
  if (outRequired != nullptr) *outRequired = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)outStates;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "readVehicleStates must be called on the owner thread."});
  }
  std::uint32_t required = 0u;
  for (const Impl::VehicleSlotEntry& vs : impl_->vehicleSlots) {
    if (vs.occupied && vs.constraint != nullptr) ++required;
  }
  if (outRequired != nullptr) *outRequired = required;
  if (required == 0u) return Result<std::uint32_t, PhysicsError>::Ok(0u);
  if (outStates.size() < required) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::BufferTooSmall,
                     "Output vehicle state buffer capacity is smaller than required live vehicle count."});
  }
  std::uint32_t dst = 0u;
  for (const Impl::VehicleSlotEntry& vs : impl_->vehicleSlots) {
    if (!vs.occupied || vs.constraint == nullptr) continue;
    outStates[dst++] = vs.latestState;
  }
  return Result<std::uint32_t, PhysicsError>::Ok(required);
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::readVehicleWheelStates(
    VehicleHandle handle,
    std::span<VehicleWheelState> outWheels,
    std::uint32_t* outRequired) const {
  if (outRequired != nullptr) *outRequired = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)handle;
  (void)outWheels;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "readVehicleWheelStates must be called on the owner thread."});
  }
  if (!impl_->isValidVehicleHandle(handle)) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::NotFound, "VehicleHandle is invalid or stale."});
  }
  const Impl::VehicleSlotEntry& vs = impl_->vehicleSlots[handle.slot];
  const std::uint32_t required = static_cast<std::uint32_t>(vs.latestWheelStates.size());
  if (outRequired != nullptr) *outRequired = required;
  if (required == 0u) return Result<std::uint32_t, PhysicsError>::Ok(0u);
  if (outWheels.size() < required) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::BufferTooSmall,
                     "Output wheel state buffer capacity is smaller than required vehicle wheel count."});
  }
  std::copy_n(vs.latestWheelStates.data(), required, outWheels.data());
  return Result<std::uint32_t, PhysicsError>::Ok(required);
#endif
}

PhysicsDeterminismInfo queryBuildDeterminismInfo() {
  return detail::buildDeterminismInfo(0u);
}

Result<SnapshotInfo, PhysicsError> inspectSnapshot(std::span<const std::uint8_t> snapshot) {
  return detail::parseAndValidateApsnSnapshot(snapshot);
}

PhysicsDeterminismInfo PhysicsWorld::getDeterminismInfo() const {
  return detail::buildDeterminismInfo(impl_ ? impl_->resolvedWorkerThreads : 0u);
}

Result<std::uint64_t, PhysicsError> PhysicsWorld::computeStateDigest() const {
#if !ATLANTIS_PHYSICS_HAS_JOLT
  return Result<std::uint64_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint64_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint64_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "computeStateDigest must be called on the owner thread."});
  }
  return computeStateDigestFromBatchWorker();
#endif
}

Result<std::uint64_t, PhysicsError> PhysicsWorld::computeStateDigestFromBatchWorker() const {
#if !ATLANTIS_PHYSICS_HAS_JOLT
  return Result<std::uint64_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint64_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  const JPH::BodyInterface& bi = impl_->physicsSystem->GetBodyInterfaceNoLock();
  detail::Fnv1a64 h;
  h.updateU8(impl_->hasStepped ? 1u : 0u);
  h.updateU64(impl_->stepCount);
  h.updateU64(impl_->lastTickIndex);

  // 1. Live non-proxy, non-ragdoll bodies in ascending slot order (worldId excluded for cross-world parity).
  h.updateU32(static_cast<std::uint32_t>(impl_->slots.size()));
  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(impl_->slots.size()); ++i) {
    const Impl::SlotEntry& s = impl_->slots[i];
    if (!s.occupied || s.isCharacterInnerProxy || s.isRagdollPart) continue;
    h.updateU32(i);
    h.updateU32(s.generation);
    h.updateEntityRef(s.entity);
    h.updateU8(static_cast<std::uint8_t>(s.motionType));
    h.updateU8(s.inBroadPhase ? 1u : 0u);
    const bool isMoving = (s.motionType != MotionType::Static);
    const bool isActive = isMoving && s.inBroadPhase && bi.IsActive(s.joltId);
    h.updateU8(isActive ? 1u : 0u);
    JPH::RVec3 pos;
    JPH::Quat rot;
    bi.GetPositionAndRotation(s.joltId, pos, rot);
    const JPH::Vec3 linVel = isMoving ? bi.GetLinearVelocity(s.joltId) : JPH::Vec3::sZero();
    const JPH::Vec3 angVel = isMoving ? bi.GetAngularVelocity(s.joltId) : JPH::Vec3::sZero();
    h.updateFloat3({static_cast<float>(pos.GetX()), static_cast<float>(pos.GetY()), static_cast<float>(pos.GetZ())});
    h.updateFloat4({rot.GetX(), rot.GetY(), rot.GetZ(), rot.GetW()});
    h.updateFloat3({linVel.GetX(), linVel.GetY(), linVel.GetZ()});
    h.updateFloat3({angVel.GetX(), angVel.GetY(), angVel.GetZ()});
  }

  // 2. Live CharacterVirtual instances in ascending slot order.
  h.updateU32(static_cast<std::uint32_t>(impl_->characterSlots.size()));
  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(impl_->characterSlots.size()); ++i) {
    const Impl::CharacterSlotEntry& cs = impl_->characterSlots[i];
    if (!cs.occupied || cs.character == nullptr) continue;
    h.updateU32(i);
    h.updateU32(cs.generation);
    h.updateEntityRef(cs.entity);
    h.updateFloat3(cs.latestState.position);
    h.updateFloat4(cs.latestState.rotation);
    h.updateFloat3(cs.latestState.linearVelocity);
    h.updateFloat3(cs.latestState.actualDisplacement);
    h.updateU32(static_cast<std::uint32_t>(cs.latestState.groundState));
    h.updateU32(cs.latestState.flags);
    h.updateFloat(cs.coyoteTimer);
    h.updateFloat(cs.jumpBufferTimer);
  }

  // 3. Live TwoBodyConstraints in ascending slot order.
  h.updateU32(static_cast<std::uint32_t>(impl_->jointSlots.size()));
  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(impl_->jointSlots.size()); ++i) {
    const Impl::JointSlotEntry& js = impl_->jointSlots[i];
    if (!js.occupied || js.constraint == nullptr) continue;
    h.updateU32(i);
    h.updateU32(js.generation);
    h.updateU32(static_cast<std::uint32_t>(js.kind));
    h.updateU8(js.broken ? 1u : 0u);
    h.updateU32(js.latestState.flags);
    h.updateFloat(js.latestState.currentAngle);
    h.updateFloat(js.latestState.currentDistance);
    h.updateFloat(js.latestState.appliedForce);
    h.updateFloat(js.latestState.appliedTorque);
  }

  // 4. Live Ragdolls and limb poses in ascending slot order.
  h.updateU32(static_cast<std::uint32_t>(impl_->ragdollSlots.size()));
  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(impl_->ragdollSlots.size()); ++i) {
    const Impl::RagdollSlotEntry& rs = impl_->ragdollSlots[i];
    if (!rs.occupied || rs.ragdoll == nullptr) continue;
    h.updateU32(i);
    h.updateU32(rs.generation);
    h.updateU32(static_cast<std::uint32_t>(rs.mode));
    h.updateU8(rs.inPhysicsSystem ? 1u : 0u);
    h.updateU32(static_cast<std::uint32_t>(rs.latestPoses.size()));
    for (const RagdollPartState& ps : rs.latestPoses) {
      h.updateU32(ps.partIndex);
      h.updateEntityRef(ps.entity);
      h.updateFloat3(ps.position);
      h.updateFloat4(ps.rotation);
      h.updateFloat3(ps.linearVelocity);
      h.updateFloat3(ps.angularVelocity);
      h.updateU32(ps.flags);
    }
  }

  // 5. Live Vehicles and per-wheel states in ascending slot order.
  h.updateU32(static_cast<std::uint32_t>(impl_->vehicleSlots.size()));
  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(impl_->vehicleSlots.size()); ++i) {
    const Impl::VehicleSlotEntry& vs = impl_->vehicleSlots[i];
    if (!vs.occupied || vs.constraint == nullptr) continue;
    h.updateU32(i);
    h.updateU32(vs.generation);
    h.updateU32(vs.latestState.flags);
    h.updateU32(vs.latestState.groundedWheelCount);
    h.updateI32(vs.latestState.currentGear);
    h.updateFloat(vs.latestState.engineRpm);
    h.updateFloat(vs.latestState.speedMetersPerSecond);
    h.updateFloat(vs.latestState.forwardSpeedMetersPerSecond);
    h.updateU32(static_cast<std::uint32_t>(vs.latestWheelStates.size()));
    for (const VehicleWheelState& ws : vs.latestWheelStates) {
      h.updateU32(ws.wheelIndex);
      h.updateU32(ws.flags);
      h.updateFloat3(ws.worldPosition);
      h.updateFloat4(ws.worldRotation);
      h.updateFloat(ws.suspensionLength);
      h.updateFloat(ws.steerAngleRadians);
      h.updateFloat(ws.rotationAngleRadians);
      h.updateFloat(ws.angularVelocity);
      h.updateFloat(ws.longitudinalSlip);
      h.updateFloat(ws.lateralSlip);
    }
  }

  // 6. Sorted contact & trigger events from the latest step.
  h.updateU32(static_cast<std::uint32_t>(impl_->lastEvents.size()));
  for (const PhysicsEvent& ev : impl_->lastEvents) {
    h.updateU32(static_cast<std::uint32_t>(ev.kind));
    h.updateU32(ev.bodyA.slot);
    h.updateU32(ev.bodyA.generation);
    h.updateU32(ev.bodyB.slot);
    h.updateU32(ev.bodyB.generation);
    h.updateEntityRef(ev.entityA);
    h.updateEntityRef(ev.entityB);
    h.updateU32(ev.tagIdA);
    h.updateU32(ev.tagIdB);
    h.updateU32(ev.colliderIdA);
    h.updateU32(ev.colliderIdB);
    h.updateFloat3(ev.contactPoint);
    h.updateFloat3(ev.contactNormal);
    h.updateFloat(ev.penetrationDepth);
    h.updateFloat(ev.normalImpulse);
  }
  return Result<std::uint64_t, PhysicsError>::Ok(h.value());
#endif
}

Result<std::uint32_t, PhysicsError> PhysicsWorld::saveSnapshot(std::span<std::uint8_t> outBuffer,
                                                               std::uint32_t* outRequiredBytes) const {
  if (outRequiredBytes != nullptr) *outRequiredBytes = 0u;
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)outBuffer;
  return Result<std::uint32_t, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "saveSnapshot must be called on the owner thread."});
  }

  auto digestRes = computeStateDigestFromBatchWorker();
  if (!digestRes.isOk()) return Result<std::uint32_t, PhysicsError>::Err(digestRes.error());

  // 1. Jolt PhysicsSystem state (Global + Bodies + Contacts) + constraints in canonical Atlantis slot order
  // (immune to mConstraintManager reordering when ragdolls toggle Disabled <-> Active; Jolt Architecture.md).
  JPH::StateRecorderImpl joltRecorder;
  impl_->physicsSystem->SaveState(
      joltRecorder, JPH::EStateRecorderState::Global | JPH::EStateRecorderState::Bodies |
                        JPH::EStateRecorderState::Contacts);
  for (const Impl::JointSlotEntry& js : impl_->jointSlots) {
    if (!js.occupied || js.constraint == nullptr) continue;
    js.constraint->SaveState(joltRecorder);
  }
  for (const Impl::RagdollSlotEntry& rs : impl_->ragdollSlots) {
    if (!rs.occupied || rs.ragdoll == nullptr) continue;
    for (std::size_t c = 0u; c < rs.ragdoll->GetConstraintCount(); ++c) {
      rs.ragdoll->GetConstraint(static_cast<int>(c))->SaveState(joltRecorder);
    }
  }
  for (const Impl::VehicleSlotEntry& vs : impl_->vehicleSlots) {
    if (!vs.occupied || vs.constraint == nullptr) continue;
    vs.constraint->SaveState(joltRecorder);
  }
  const std::string joltBytes = joltRecorder.GetData();

  // 2. CharacterVirtual states in ascending slot order (not included by PhysicsSystem::SaveState).
  JPH::StateRecorderImpl charRecorder;
  for (const Impl::CharacterSlotEntry& cs : impl_->characterSlots) {
    if (!cs.occupied || cs.character == nullptr) continue;
    cs.character->SaveState(charRecorder);
  }
  const std::string charBytes = charRecorder.GetData();

  // 3. Atlantis wrapper & reconciler state in canonical slot order.
  std::vector<std::uint8_t> atlantisBytes;
  atlantisBytes.reserve(1024u);
  detail::BinaryWriter w(atlantisBytes);
  w.writeU8(impl_->hasStepped ? 1u : 0u);
  w.writeU64(impl_->lastTickIndex);
  w.writeU64(impl_->stepCount);
  w.writeU32(impl_->lastActiveDynamicCount);

  w.writeU32(static_cast<std::uint32_t>(impl_->slots.size()));
  for (const Impl::SlotEntry& s : impl_->slots) {
    if (!s.occupied) continue;
    w.writeU8(s.inBroadPhase ? 1u : 0u);
    w.writeU8(s.wasActiveLastStep ? 1u : 0u);
    w.writeU8(s.teleportedSinceLastStep ? 1u : 0u);
    w.writeU8(s.forceEmitNextStep ? 1u : 0u);
  }

  w.writeU32(static_cast<std::uint32_t>(impl_->characterSlots.size()));
  for (const Impl::CharacterSlotEntry& cs : impl_->characterSlots) {
    if (!cs.occupied || cs.character == nullptr) continue;
    w.writeU8(cs.teleportedSinceLastStep ? 1u : 0u);
    w.writeFloat(cs.coyoteTimer);
    w.writeFloat(cs.jumpBufferTimer);
    w.writeFloat(cs.lastGravityFactor);
    w.writeFloat(cs.lastAirControl);
    w.writeFloat(cs.lastJumpSpeed);
    w.writeFloat(cs.lastCoyoteTime);
    w.writeFloat(cs.lastJumpBufferTime);
    w.writeFloat3(cs.latestState.position);
    w.writeFloat4(cs.latestState.rotation);
    w.writeFloat3(cs.latestState.linearVelocity);
    w.writeFloat3(cs.latestState.actualDisplacement);
    w.writeFloat3(cs.latestState.groundPosition);
    w.writeFloat3(cs.latestState.groundNormal);
    w.writeFloat3(cs.latestState.groundVelocity);
    w.writeBodyHandleNoWorld(cs.latestState.groundBody);
    w.writeEntityRef(cs.latestState.groundEntity);
    w.writeU32(static_cast<std::uint32_t>(cs.latestState.groundState));
    w.writeU32(cs.latestState.flags);
  }

  w.writeU32(static_cast<std::uint32_t>(impl_->jointSlots.size()));
  for (const Impl::JointSlotEntry& js : impl_->jointSlots) {
    if (!js.occupied || js.constraint == nullptr) continue;
    w.writeU8(js.broken ? 1u : 0u);
    w.writeU8(js.activeDisabledPair ? 1u : 0u);
    w.writeU32(js.latestState.flags);
    w.writeFloat(js.latestState.currentAngle);
    w.writeFloat(js.latestState.currentDistance);
    w.writeFloat(js.latestState.appliedForce);
    w.writeFloat(js.latestState.appliedTorque);
  }

  w.writeU32(static_cast<std::uint32_t>(impl_->ragdollSlots.size()));
  for (const Impl::RagdollSlotEntry& rs : impl_->ragdollSlots) {
    if (!rs.occupied || rs.ragdoll == nullptr) continue;
    w.writeU8(rs.inPhysicsSystem ? 1u : 0u);
    w.writeU32(static_cast<std::uint32_t>(rs.mode));
    w.writeU32(static_cast<std::uint32_t>(rs.targetPoses.size()));
    for (const RagdollPartPose& pose : rs.targetPoses) {
      w.writeFloat3(pose.position);
      w.writeFloat4(pose.rotation);
    }
  }

  detail::ReconcilerSnapshotState recState;
  impl_->reconciler.exportState(recState);
  detail::serializeReconcilerState(w, recState);

  const std::uint64_t total64 = static_cast<std::uint64_t>(detail::kApsnHeaderBytes) + joltBytes.size() +
                                charBytes.size() + atlantisBytes.size();
  if (total64 > 0xFFFFFFFFull) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::SimulationError, "APSN snapshot exceeds 4 GiB limit."});
  }
  const std::uint32_t totalBytes = static_cast<std::uint32_t>(total64);
  if (outRequiredBytes != nullptr) *outRequiredBytes = totalBytes;
  if (outBuffer.size() < totalBytes) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::BufferTooSmall,
                     "Output snapshot buffer capacity is smaller than required APSN byte length."});
  }

  detail::Fnv1a64 checksum;
  checksum.updateBytes(joltBytes.data(), joltBytes.size());
  checksum.updateBytes(charBytes.data(), charBytes.size());
  checksum.updateBytes(atlantisBytes.data(), atlantisBytes.size());

  SnapshotInfo info{};
  info.formatVersion = kSnapshotFormatVersion;
  info.headerSize = detail::kApsnHeaderBytes;
  info.flags = impl_->hasStepped ? detail::kApsnFlagHasStepped : 0u;
  info.hasStepped = impl_->hasStepped;
  info.topologyHash = impl_->computeTopologyHash();
  info.stepCount = impl_->stepCount;
  info.lastTickIndex = impl_->lastTickIndex;
  info.stateDigest = digestRes.value();
  info.joltPayloadBytes = static_cast<std::uint32_t>(joltBytes.size());
  info.characterPayloadBytes = static_cast<std::uint32_t>(charBytes.size());
  info.atlantisPayloadBytes = static_cast<std::uint32_t>(atlantisBytes.size());
  info.payloadChecksum = checksum.value();

  detail::writeApsnHeader(outBuffer.subspan(0u, detail::kApsnHeaderBytes), info);
  std::size_t off = detail::kApsnHeaderBytes;
  if (!joltBytes.empty()) {
    std::memcpy(outBuffer.data() + off, joltBytes.data(), joltBytes.size());
    off += joltBytes.size();
  }
  if (!charBytes.empty()) {
    std::memcpy(outBuffer.data() + off, charBytes.data(), charBytes.size());
    off += charBytes.size();
  }
  if (!atlantisBytes.empty()) {
    std::memcpy(outBuffer.data() + off, atlantisBytes.data(), atlantisBytes.size());
  }
  return Result<std::uint32_t, PhysicsError>::Ok(totalBytes);
#endif
}

Result<bool, PhysicsError> PhysicsWorld::restoreSnapshot(std::span<const std::uint8_t> snapshot) {
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)snapshot;
  return Result<bool, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  if (!impl_ || !impl_->physicsSystem) {
    return Result<bool, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }
  if (!impl_->isOwnerThread()) {
    return Result<bool, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "restoreSnapshot must be called on the owner thread."});
  }
  return restoreSnapshotFromBatchWorker(snapshot);
#endif
}

Result<bool, PhysicsError> PhysicsWorld::restoreSnapshotFromBatchWorker(std::span<const std::uint8_t> snapshot) {
#if !ATLANTIS_PHYSICS_HAS_JOLT
  (void)snapshot;
  return Result<bool, PhysicsError>::Err(
      PhysicsError{PhysicsErrorCode::BackendUnavailable, "Jolt Physics backend is disabled."});
#else
  using R = Result<bool, PhysicsError>;
  if (!impl_ || !impl_->physicsSystem) {
    return R::Err(PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld is not initialized."});
  }

  // 1. Atomic pre-validation of header, bounds, checksum, topologyHash, and Atlantis payload before any live mutation.
  auto infoRes = detail::parseAndValidateApsnSnapshot(snapshot);
  if (!infoRes.isOk()) return R::Err(infoRes.error());
  const SnapshotInfo& info = infoRes.value();

  const std::uint64_t liveTopology = impl_->computeTopologyHash();
  if (info.topologyHash != liveTopology) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument,
                               "APSN snapshot topologyHash does not match the live PhysicsWorld topology."});
  }

  const std::span<const std::uint8_t> joltSpan = snapshot.subspan(detail::kApsnHeaderBytes, info.joltPayloadBytes);
  const std::span<const std::uint8_t> charSpan =
      snapshot.subspan(detail::kApsnHeaderBytes + info.joltPayloadBytes, info.characterPayloadBytes);
  const std::span<const std::uint8_t> atlantisSpan = snapshot.subspan(
      detail::kApsnHeaderBytes + info.joltPayloadBytes + info.characterPayloadBytes, info.atlantisPayloadBytes);

  struct ParsedBodyState {
    bool inBroadPhase = false;
    bool wasActiveLastStep = false;
    bool teleportedSinceLastStep = false;
    bool forceEmitNextStep = false;
  };
  struct ParsedCharState {
    bool teleportedSinceLastStep = false;
    float coyoteTimer = 0.0f;
    float jumpBufferTimer = 0.0f;
    float lastGravityFactor = 1.0f;
    float lastAirControl = 0.35f;
    float lastJumpSpeed = 8.0f;
    float lastCoyoteTime = 0.12f;
    float lastJumpBufferTime = 0.12f;
    CharacterState latestState{};
  };
  struct ParsedJointState {
    bool broken = false;
    bool activeDisabledPair = false;
    std::uint32_t flags = 0u;
    float currentAngle = 0.0f;
    float currentDistance = 0.0f;
    float appliedForce = 0.0f;
    float appliedTorque = 0.0f;
  };
  struct ParsedRagdollState {
    bool inPhysicsSystem = false;
    RagdollMode mode = RagdollMode::Dynamic;
    std::vector<RagdollPartPose> targetPoses;
  };

  detail::BinaryReader r(atlantisSpan);
  const bool savedHasStepped = (r.readU8() != 0u);
  const std::uint64_t savedLastTick = r.readU64();
  const std::uint64_t savedStepCount = r.readU64();
  const std::uint32_t savedActiveDyn = r.readU32();

  const std::uint32_t bodySlotCount = r.readU32();
  if (!r.ok() || bodySlotCount != impl_->slots.size()) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "APSN body slot table mismatch."});
  }
  std::vector<ParsedBodyState> parsedBodies(bodySlotCount);
  for (std::uint32_t i = 0u; i < bodySlotCount; ++i) {
    if (!impl_->slots[i].occupied) continue;
    parsedBodies[i].inBroadPhase = (r.readU8() != 0u);
    parsedBodies[i].wasActiveLastStep = (r.readU8() != 0u);
    parsedBodies[i].teleportedSinceLastStep = (r.readU8() != 0u);
    parsedBodies[i].forceEmitNextStep = (r.readU8() != 0u);
  }

  const std::uint32_t charSlotCount = r.readU32();
  if (!r.ok() || charSlotCount != impl_->characterSlots.size()) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "APSN character slot table mismatch."});
  }
  std::vector<ParsedCharState> parsedChars(charSlotCount);
  for (std::uint32_t i = 0u; i < charSlotCount; ++i) {
    if (!impl_->characterSlots[i].occupied || impl_->characterSlots[i].character == nullptr) continue;
    ParsedCharState& pc = parsedChars[i];
    pc.teleportedSinceLastStep = (r.readU8() != 0u);
    pc.coyoteTimer = r.readFloat();
    pc.jumpBufferTimer = r.readFloat();
    pc.lastGravityFactor = r.readFloat();
    pc.lastAirControl = r.readFloat();
    pc.lastJumpSpeed = r.readFloat();
    pc.lastCoyoteTime = r.readFloat();
    pc.lastJumpBufferTime = r.readFloat();
    pc.latestState = impl_->characterSlots[i].latestState;
    pc.latestState.character = CharacterHandle{impl_->worldId, i, impl_->characterSlots[i].generation};
    pc.latestState.entity = impl_->characterSlots[i].entity;
    pc.latestState.innerBody = impl_->characterSlots[i].innerBodyHandle;
    pc.latestState.position = r.readFloat3();
    pc.latestState.rotation = r.readFloat4();
    pc.latestState.linearVelocity = r.readFloat3();
    pc.latestState.actualDisplacement = r.readFloat3();
    pc.latestState.groundPosition = r.readFloat3();
    pc.latestState.groundNormal = r.readFloat3();
    pc.latestState.groundVelocity = r.readFloat3();
    pc.latestState.groundBody = r.readBodyHandleNoWorld(impl_->worldId);
    pc.latestState.groundEntity = r.readEntityRef();
    pc.latestState.groundState = static_cast<CharacterGroundState>(r.readU32());
    pc.latestState.flags = r.readU32();
  }

  const std::uint32_t jointSlotCount = r.readU32();
  if (!r.ok() || jointSlotCount != impl_->jointSlots.size()) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "APSN joint slot table mismatch."});
  }
  std::vector<ParsedJointState> parsedJoints(jointSlotCount);
  for (std::uint32_t i = 0u; i < jointSlotCount; ++i) {
    if (!impl_->jointSlots[i].occupied || impl_->jointSlots[i].constraint == nullptr) continue;
    parsedJoints[i].broken = (r.readU8() != 0u);
    parsedJoints[i].activeDisabledPair = (r.readU8() != 0u);
    parsedJoints[i].flags = r.readU32();
    parsedJoints[i].currentAngle = r.readFloat();
    parsedJoints[i].currentDistance = r.readFloat();
    parsedJoints[i].appliedForce = r.readFloat();
    parsedJoints[i].appliedTorque = r.readFloat();
  }

  const std::uint32_t ragdollSlotCount = r.readU32();
  if (!r.ok() || ragdollSlotCount != impl_->ragdollSlots.size()) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "APSN ragdoll slot table mismatch."});
  }
  std::vector<ParsedRagdollState> parsedRagdolls(ragdollSlotCount);
  for (std::uint32_t i = 0u; i < ragdollSlotCount; ++i) {
    if (!impl_->ragdollSlots[i].occupied || impl_->ragdollSlots[i].ragdoll == nullptr) continue;
    parsedRagdolls[i].inPhysicsSystem = (r.readU8() != 0u);
    parsedRagdolls[i].mode = static_cast<RagdollMode>(r.readU32());
    const std::uint32_t poseCount = r.readU32();
    if (!r.ok() || poseCount > kMaxRagdollParts) {
      return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "APSN ragdoll target pose count invalid."});
    }
    parsedRagdolls[i].targetPoses.resize(poseCount);
    for (std::uint32_t p = 0u; p < poseCount; ++p) {
      parsedRagdolls[i].targetPoses[p].position = r.readFloat3();
      parsedRagdolls[i].targetPoses[p].rotation = r.readFloat4();
    }
  }

  detail::ReconcilerSnapshotState parsedRec;
  if (!detail::deserializeReconcilerState(r, impl_->worldId, parsedRec) || !r.atEnd()) {
    return R::Err(PhysicsError{PhysicsErrorCode::InvalidArgument, "APSN Atlantis payload is malformed or truncated."});
  }

  // 2. Synchronize BroadPhase membership before Jolt PhysicsSystem::RestoreState updates AABBs.
  JPH::BodyInterface& bi = impl_->physicsSystem->GetBodyInterfaceNoLock();
  for (std::uint32_t i = 0u; i < ragdollSlotCount; ++i) {
    Impl::RagdollSlotEntry& rs = impl_->ragdollSlots[i];
    if (!rs.occupied || rs.ragdoll == nullptr) continue;
    if (rs.inPhysicsSystem != parsedRagdolls[i].inPhysicsSystem) {
      if (parsedRagdolls[i].inPhysicsSystem) {
        rs.ragdoll->AddToPhysicsSystem(JPH::EActivation::DontActivate, /*inLockBodies=*/false);
      } else {
        rs.ragdoll->RemoveFromPhysicsSystem(/*inLockBodies=*/false);
      }
      rs.inPhysicsSystem = parsedRagdolls[i].inPhysicsSystem;
      impl_->syncRagdollLimbSlots(rs);
    }
  }
  for (std::uint32_t i = 0u; i < bodySlotCount; ++i) {
    Impl::SlotEntry& s = impl_->slots[i];
    if (!s.occupied || s.isCharacterInnerProxy || s.isRagdollPart) continue;
    if (s.inBroadPhase != parsedBodies[i].inBroadPhase) {
      if (parsedBodies[i].inBroadPhase) {
        bi.AddBody(s.joltId, JPH::EActivation::DontActivate);
      } else {
        bi.RemoveBody(s.joltId);
      }
      s.inBroadPhase = parsedBodies[i].inBroadPhase;
    }
  }

  // 3. Restore Jolt PhysicsSystem (Global + Bodies + Contacts), canonical slot constraints, and CharacterVirtuals.
  JPH::StateRecorderImpl joltRecorder;
  if (!joltSpan.empty()) joltRecorder.WriteBytes(joltSpan.data(), joltSpan.size());
  joltRecorder.Rewind();
  if (!impl_->physicsSystem->RestoreState(joltRecorder) || joltRecorder.IsFailed()) {
    return R::Err(PhysicsError{PhysicsErrorCode::SimulationError,
                               "Jolt PhysicsSystem::RestoreState rejected the APSN Jolt payload."});
  }
  for (Impl::JointSlotEntry& js : impl_->jointSlots) {
    if (!js.occupied || js.constraint == nullptr) continue;
    js.constraint->RestoreState(joltRecorder);
  }
  for (Impl::RagdollSlotEntry& rs : impl_->ragdollSlots) {
    if (!rs.occupied || rs.ragdoll == nullptr) continue;
    for (std::size_t c = 0u; c < rs.ragdoll->GetConstraintCount(); ++c) {
      rs.ragdoll->GetConstraint(static_cast<int>(c))->RestoreState(joltRecorder);
    }
  }
  for (Impl::VehicleSlotEntry& vs : impl_->vehicleSlots) {
    if (!vs.occupied || vs.constraint == nullptr) continue;
    vs.constraint->RestoreState(joltRecorder);
  }
  if (joltRecorder.IsFailed()) {
    return R::Err(PhysicsError{PhysicsErrorCode::SimulationError,
                               "Jolt Constraint::RestoreState failed on APSN constraint payload."});
  }

  if (!charSpan.empty()) {
    JPH::StateRecorderImpl charRecorder;
    charRecorder.WriteBytes(charSpan.data(), charSpan.size());
    charRecorder.Rewind();
    for (Impl::CharacterSlotEntry& cs : impl_->characterSlots) {
      if (!cs.occupied || cs.character == nullptr) continue;
      cs.character->RestoreState(charRecorder);
      if (charRecorder.IsFailed()) {
        return R::Err(PhysicsError{PhysicsErrorCode::SimulationError,
                                   "Jolt CharacterVirtual::RestoreState failed on APSN character payload."});
      }
    }
  }

  // 4. Commit Atlantis wrapper, reconciler, and refreshed readback caches; clear pending queues & transient events.
  impl_->hasStepped = savedHasStepped;
  impl_->lastTickIndex = savedLastTick;
  impl_->stepCount = savedStepCount;
  impl_->lastActiveDynamicCount = savedActiveDyn;
  impl_->retiredBodyIds.clear();
  impl_->destroyedBodyIds.clear();
  impl_->contactListener.clearStepBuffers();
  impl_->lastEvents.clear();
  impl_->lastChanges.clear();
  impl_->lastCharacterStates.clear();

  for (std::uint32_t i = 0u; i < bodySlotCount; ++i) {
    Impl::SlotEntry& s = impl_->slots[i];
    if (!s.occupied) continue;
    s.wasActiveLastStep = parsedBodies[i].wasActiveLastStep;
    s.teleportedSinceLastStep = parsedBodies[i].teleportedSinceLastStep;
    s.forceEmitNextStep = parsedBodies[i].forceEmitNextStep;
    s.pendingForce = {0.0f, 0.0f, 0.0f};
    s.hasPendingKinematicTarget = false;
    if (!s.isCharacterInnerProxy && !s.isRagdollPart && s.motionType != MotionType::Static) {
      JPH::RVec3 pos;
      JPH::Quat rot;
      bi.GetPositionAndRotation(s.joltId, pos, rot);
      const JPH::Vec3 linVel = bi.GetLinearVelocity(s.joltId);
      const JPH::Vec3 angVel = bi.GetAngularVelocity(s.joltId);
      const bool isActive = s.inBroadPhase && bi.IsActive(s.joltId);
      BodyState st{};
      st.handle = BodyHandle{impl_->worldId, i, s.generation};
      st.entity = s.entity;
      st.position = {static_cast<float>(pos.GetX()), static_cast<float>(pos.GetY()), static_cast<float>(pos.GetZ())};
      st.rotation = {rot.GetX(), rot.GetY(), rot.GetZ(), rot.GetW()};
      st.linearVelocity = {linVel.GetX(), linVel.GetY(), linVel.GetZ()};
      st.angularVelocity = {angVel.GetX(), angVel.GetY(), angVel.GetZ()};
      if (s.motionType == MotionType::Dynamic && !isActive) st.flags |= toMask(BodyStateFlags::IsSleeping);
      impl_->lastChanges.push_back(st);
    }
  }

  for (std::uint32_t i = 0u; i < charSlotCount; ++i) {
    Impl::CharacterSlotEntry& cs = impl_->characterSlots[i];
    if (!cs.occupied || cs.character == nullptr) continue;
    cs.hasPendingControl = false;
    cs.teleportedSinceLastStep = parsedChars[i].teleportedSinceLastStep;
    cs.coyoteTimer = parsedChars[i].coyoteTimer;
    cs.jumpBufferTimer = parsedChars[i].jumpBufferTimer;
    cs.lastGravityFactor = parsedChars[i].lastGravityFactor;
    cs.lastAirControl = parsedChars[i].lastAirControl;
    cs.lastJumpSpeed = parsedChars[i].lastJumpSpeed;
    cs.lastCoyoteTime = parsedChars[i].lastCoyoteTime;
    cs.lastJumpBufferTime = parsedChars[i].lastJumpBufferTime;
    cs.latestState = parsedChars[i].latestState;
    impl_->lastCharacterStates.push_back(cs.latestState);
  }

  for (std::uint32_t i = 0u; i < jointSlotCount; ++i) {
    Impl::JointSlotEntry& js = impl_->jointSlots[i];
    if (!js.occupied || js.constraint == nullptr) continue;
    js.broken = parsedJoints[i].broken;
    if (js.activeDisabledPair != parsedJoints[i].activeDisabledPair) {
      if (parsedJoints[i].activeDisabledPair) {
        impl_->contactListener.addDisabledBodyPair(js.disabledPairKey);
      } else {
        impl_->contactListener.removeDisabledBodyPair(js.disabledPairKey);
      }
      js.activeDisabledPair = parsedJoints[i].activeDisabledPair;
    }
    js.latestState.flags = parsedJoints[i].flags;
    js.latestState.currentAngle = parsedJoints[i].currentAngle;
    js.latestState.currentDistance = parsedJoints[i].currentDistance;
    js.latestState.appliedForce = parsedJoints[i].appliedForce;
    js.latestState.appliedTorque = parsedJoints[i].appliedTorque;
  }

  for (std::uint32_t i = 0u; i < ragdollSlotCount; ++i) {
    Impl::RagdollSlotEntry& rs = impl_->ragdollSlots[i];
    if (!rs.occupied || rs.ragdoll == nullptr) continue;
    rs.hasPendingControl = false;
    rs.mode = parsedRagdolls[i].mode;
    rs.targetPoses = std::move(parsedRagdolls[i].targetPoses);
    detail::snapshotJoltRagdollPoses(*rs.ragdoll, *impl_->physicsSystem, rs.inPhysicsSystem,
                                     RagdollHandle{impl_->worldId, i, rs.generation}, rs.partEntities,
                                     rs.latestPoses);
  }

  const auto resolveContactEntity = [this](JPH::BodyID bid) -> EntityRef {
    const Impl::SlotEntry* s = impl_->tryResolveJoltBody(bid);
    return (s != nullptr) ? s->entity : EntityRef{};
  };
  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(impl_->vehicleSlots.size()); ++i) {
    Impl::VehicleSlotEntry& vs = impl_->vehicleSlots[i];
    if (!vs.occupied || vs.constraint == nullptr) continue;
    vs.hasPendingControl = false;
    detail::snapshotJoltVehicleState(*vs.constraint, VehicleHandle{impl_->worldId, i, vs.generation},
                                     vs.chassisBody, vs.chassisEntity, vs.tagId, vs.wheelEntities,
                                     resolveContactEntity, vs.latestState, vs.latestWheelStates);
  }

  impl_->reconciler.restoreState(parsedRec, impl_->worldId);
  return R::Ok(true);
#endif
}

std::uint64_t PhysicsWorld::computeTopologyHashForBatch() const noexcept {
#if ATLANTIS_PHYSICS_HAS_JOLT
  return (impl_ && impl_->physicsSystem) ? impl_->computeTopologyHash() : 0u;
#else
  return 0u;
#endif
}

PhysicsWorldStats PhysicsWorld::stats() const noexcept {
  PhysicsWorldStats s{};
#if ATLANTIS_PHYSICS_HAS_JOLT
  if (impl_) {
    s.liveBodies = impl_->liveCount;
    s.activeDynamicBodies = impl_->lastActiveDynamicCount;
    s.maxBodies = impl_->config.maxBodies;
    s.stepCount = impl_->stepCount;
    s.tempAllocatorBytes = impl_->config.tempAllocatorBytes;
  }
#endif
  return s;
}

}  // namespace atlantis::physics
