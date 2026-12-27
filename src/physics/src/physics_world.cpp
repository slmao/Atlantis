#include <atlantis/physics/physics_world.h>

#include "jolt_runtime.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Jolt.h>
#include <Jolt/Core/JobSystemSingleThreaded.h>
#include <Jolt/Core/TempAllocator.h>
#include <Jolt/Physics/Body/BodyCreationSettings.h>
#include <Jolt/Physics/Body/BodyInterface.h>
#include <Jolt/Physics/Collision/Shape/BoxShape.h>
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

#if ATLANTIS_PHYSICS_HAS_JOLT

namespace layers {
static constexpr JPH::ObjectLayer kNonMoving = 0u;
static constexpr JPH::ObjectLayer kMoving = 1u;
static constexpr JPH::ObjectLayer kNumLayers = 2u;
}  // namespace layers

namespace broadphase_layers {
static constexpr JPH::BroadPhaseLayer kNonMoving(0u);
static constexpr JPH::BroadPhaseLayer kMoving(1u);
static constexpr JPH::uint kNumLayers = 2u;
}  // namespace broadphase_layers

class P0ObjectLayerPairFilter final : public JPH::ObjectLayerPairFilter {
 public:
  bool ShouldCollide(JPH::ObjectLayer a, JPH::ObjectLayer b) const override {
    switch (a) {
      case layers::kNonMoving:
        return b == layers::kMoving;
      case layers::kMoving:
        return b == layers::kNonMoving || b == layers::kMoving;
      default:
        return false;
    }
  }
};

class P0BroadPhaseLayerInterface final : public JPH::BroadPhaseLayerInterface {
 public:
  P0BroadPhaseLayerInterface() {
    map_[layers::kNonMoving] = broadphase_layers::kNonMoving;
    map_[layers::kMoving] = broadphase_layers::kMoving;
  }

  JPH::uint GetNumBroadPhaseLayers() const override { return broadphase_layers::kNumLayers; }

  JPH::BroadPhaseLayer GetBroadPhaseLayer(JPH::ObjectLayer layer) const override {
    return map_[layer < layers::kNumLayers ? layer : layers::kNonMoving];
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

class P0ObjectVsBroadPhaseLayerFilter final : public JPH::ObjectVsBroadPhaseLayerFilter {
 public:
  bool ShouldCollide(JPH::ObjectLayer a, JPH::BroadPhaseLayer b) const override {
    switch (a) {
      case layers::kNonMoving:
        return b == broadphase_layers::kMoving;
      case layers::kMoving:
        return true;
      default:
        return false;
    }
  }
};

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

#if ATLANTIS_PHYSICS_HAS_JOLT
  P0BroadPhaseLayerInterface bpLayerInterface;
  P0ObjectVsBroadPhaseLayerFilter objVsBpFilter;
  P0ObjectLayerPairFilter objLayerPairFilter;
  std::unique_ptr<JPH::TempAllocatorImplWithMallocFallback> tempAllocator;
  std::unique_ptr<JPH::JobSystemSingleThreaded> jobSystem;
  std::unique_ptr<JPH::PhysicsSystem> physicsSystem;

  struct SlotEntry {
    std::uint32_t generation = 0u;
    bool occupied = false;
    bool inBroadPhase = false;
    bool wasActiveLastStep = false;
    bool teleportedSinceLastStep = false;
    bool forceEmitNextStep = false;
    MotionType motionType = MotionType::Static;
    EntityRef entity{};
    JPH::BodyID joltId{};
  };

  std::vector<SlotEntry> slots;
  std::vector<std::uint32_t> freeSlots;
  std::uint32_t liveCount = 0u;
  std::uint32_t lastActiveDynamicCount = 0u;
  bool hasStepped = false;
  std::uint64_t lastTickIndex = 0u;
  std::uint64_t stepCount = 0u;
  std::vector<BodyState> lastChanges;
  // Reusable scratch buffers for zero-allocation steady-state pre-validation.
  std::vector<std::uint8_t> scratchDestroyed;
  std::vector<std::uint8_t> scratchEnabled;

  ~Impl() {
    if (physicsSystem) {
      JPH::BodyInterface& bi = physicsSystem->GetBodyInterfaceNoLock();
      for (SlotEntry& s : slots) {
        if (!s.occupied) continue;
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
  }

  [[nodiscard]] bool isOwnerThread() const noexcept { return std::this_thread::get_id() == ownerThread; }

  [[nodiscard]] bool isValidHandle(const BodyHandle& h) const noexcept {
    if (h.worldId != worldId || h.generation == 0u || h.slot >= slots.size()) return false;
    const SlotEntry& s = slots[h.slot];
    return s.occupied && s.generation == h.generation;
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

  try {
    auto impl = std::make_unique<Impl>();
    impl->runtimeLease = detail::acquireJoltRuntimeLease();
    impl->worldId = g_nextWorldId.fetch_add(1u, std::memory_order_relaxed);
    if (impl->worldId == 0u) impl->worldId = g_nextWorldId.fetch_add(1u, std::memory_order_relaxed);
    impl->ownerThread = std::this_thread::get_id();
    impl->config = config;

    impl->tempAllocator = std::make_unique<JPH::TempAllocatorImplWithMallocFallback>(config.tempAllocatorBytes);
    impl->jobSystem = std::make_unique<JPH::JobSystemSingleThreaded>(JPH::cMaxPhysicsJobs);
    impl->physicsSystem = std::make_unique<JPH::PhysicsSystem>();
    impl->physicsSystem->Init(config.maxBodies, /*inNumBodyMutexes=*/0u, config.maxBodyPairs,
                              config.maxContactConstraints, impl->bpLayerInterface, impl->objVsBpFilter,
                              impl->objLayerPairFilter);
    // Tighten penetration slop from Jolt's 2cm default to 5mm so 1m resting bodies do not visibly sink into floors.
    JPH::PhysicsSettings physSettings = impl->physicsSystem->GetPhysicsSettings();
    physSettings.mPenetrationSlop = 0.005f;
    impl->physicsSystem->SetPhysicsSettings(physSettings);
    impl->physicsSystem->SetGravity(JPH::Vec3(config.gravity[0], config.gravity[1], config.gravity[2]));

    impl->slots.reserve(std::min<std::uint32_t>(config.maxBodies, 256u));
    impl->lastChanges.reserve(std::min<std::uint32_t>(config.maxBodies, 256u));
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
  if (!impl_->isOwnerThread()) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused, "PhysicsWorld::applyCommands must be called on the owner thread."});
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

  // Phase 1: Full atomic pre-validation before any Jolt mutation (Spec 0344 R2).
  const std::size_t existingSlots = impl_->slots.size();
  impl_->scratchDestroyed.assign(existingSlots, 0u);
  impl_->scratchEnabled.resize(existingSlots);
  for (std::size_t s = 0; s < existingSlots; ++s) {
    impl_->scratchEnabled[s] = impl_->slots[s].inBroadPhase ? 1u : 0u;
  }
  std::uint32_t projectedLive = impl_->liveCount;

  for (std::uint32_t i = 0u; i < static_cast<std::uint32_t>(commands.size()); ++i) {
    const PhysicsCommand& cmd = commands[i];
    switch (cmd.kind) {
      case PhysicsCommandKind::CreateBoxBody: {
        if (cmd.motionType != MotionType::Static && cmd.motionType != MotionType::Dynamic) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "Invalid motionType in CreateBoxBody.");
        }
        if (!isFinite3(cmd.position) || !isFinite3(cmd.halfExtents) || !isFinite3(cmd.linearVelocity) ||
            !isFinite3(cmd.angularVelocity)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "Non-finite vector in CreateBoxBody.");
        }
        if (!(cmd.halfExtents[0] > 0.0f && cmd.halfExtents[1] > 0.0f && cmd.halfExtents[2] > 0.0f)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "CreateBoxBody halfExtents must be strictly positive.");
        }
        if (!isUnitScale(cmd.scale)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument,
                        "P0 CreateBoxBody requires unit scale (1, 1, 1); non-unit scale is rejected.");
        }
        std::array<float, 4> normQ{};
        if (!tryNormalizeQuat(cmd.rotation, normQ)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "CreateBoxBody rotation quaternion is invalid.");
        }
        if (!std::isfinite(cmd.friction) || cmd.friction < 0.0f || !std::isfinite(cmd.restitution) ||
            cmd.restitution < 0.0f || !std::isfinite(cmd.linearDamping) || cmd.linearDamping < 0.0f ||
            !std::isfinite(cmd.angularDamping) || cmd.angularDamping < 0.0f) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "CreateBoxBody material/damping values must be finite >= 0.");
        }
        if (cmd.motionType == MotionType::Dynamic && (!std::isfinite(cmd.mass) || !(cmd.mass > 0.0f))) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "Dynamic CreateBoxBody mass must be finite and > 0.");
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
        if (!isFinite3(cmd.impulse)) {
          return failAt(i, PhysicsErrorCode::InvalidArgument, "AddImpulse vector must be finite.");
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
    const PhysicsCommand& cmd = commands[i];
    switch (cmd.kind) {
      case PhysicsCommandKind::CreateBoxBody: {
        std::array<float, 4> q{};
        (void)tryNormalizeQuat(cmd.rotation, q);

        // Clamp convex radius cleanly when half-extents are smaller than Jolt's default 0.05 m radius.
        const float minHalf = std::min({cmd.halfExtents[0], cmd.halfExtents[1], cmd.halfExtents[2]});
        const float convexRadius = std::min(JPH::cDefaultConvexRadius, minHalf * 0.5f);
        JPH::BoxShapeSettings shapeSettings(
            JPH::Vec3(cmd.halfExtents[0], cmd.halfExtents[1], cmd.halfExtents[2]), convexRadius);
        shapeSettings.SetEmbedded();
        const JPH::ShapeSettings::ShapeResult shapeResult = shapeSettings.Create();
        if (shapeResult.HasError()) {
          return failAt(i, PhysicsErrorCode::SimulationError,
                        std::string("Jolt BoxShape creation failed: ") + shapeResult.GetError().c_str());
        }

        const bool isDynamic = (cmd.motionType == MotionType::Dynamic);
        const JPH::EMotionType joltMotion = isDynamic ? JPH::EMotionType::Dynamic : JPH::EMotionType::Static;
        const JPH::ObjectLayer joltLayer = isDynamic ? layers::kMoving : layers::kNonMoving;

        JPH::BodyCreationSettings settings(shapeResult.Get(),
                                           JPH::RVec3(cmd.position[0], cmd.position[1], cmd.position[2]),
                                           JPH::Quat(q[0], q[1], q[2], q[3]), joltMotion, joltLayer);
        settings.mFriction = cmd.friction;
        settings.mRestitution = cmd.restitution;
        settings.mLinearDamping = cmd.linearDamping;
        settings.mAngularDamping = cmd.angularDamping;
        settings.mAllowSleeping = cmd.allowSleep;
        if (isDynamic) {
          settings.mOverrideMassProperties = JPH::EOverrideMassProperties::CalculateInertia;
          settings.mMassPropertiesOverride.mMass = cmd.mass;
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
        slot.motionType = cmd.motionType;
        slot.entity = cmd.entity;
        slot.joltId = body->GetID();
        slot.teleportedSinceLastStep = false;
        slot.forceEmitNextStep = isDynamic;

        if (cmd.enabled) {
          bi.AddBody(slot.joltId, isDynamic ? JPH::EActivation::Activate : JPH::EActivation::DontActivate);
          slot.inBroadPhase = true;
          slot.wasActiveLastStep = isDynamic;
        } else {
          slot.wasActiveLastStep = false;
        }

        ++impl_->liveCount;
        if (!outHandles.empty()) {
          outHandles[i] = BodyHandle{impl_->worldId, slotIdx, slot.generation};
        }
        break;
      }

      case PhysicsCommandKind::DestroyBody: {
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        if (slot.inBroadPhase) {
          bi.RemoveBody(slot.joltId);
          slot.inBroadPhase = false;
        }
        bi.DestroyBody(slot.joltId);
        slot.joltId = JPH::BodyID();
        slot.occupied = false;
        slot.wasActiveLastStep = false;
        slot.teleportedSinceLastStep = false;
        slot.forceEmitNextStep = false;
        slot.entity = EntityRef{};
        impl_->freeSlots.push_back(cmd.handle.slot);
        --impl_->liveCount;
        break;
      }

      case PhysicsCommandKind::SetBodyEnabled: {
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        if (cmd.enabled && !slot.inBroadPhase) {
          const bool isDynamic = (slot.motionType == MotionType::Dynamic);
          bi.AddBody(slot.joltId, isDynamic ? JPH::EActivation::Activate : JPH::EActivation::DontActivate);
          slot.inBroadPhase = true;
          slot.wasActiveLastStep = isDynamic;
          if (isDynamic) slot.forceEmitNextStep = true;
        } else if (!cmd.enabled && slot.inBroadPhase) {
          bi.RemoveBody(slot.joltId);
          slot.inBroadPhase = false;
          slot.wasActiveLastStep = false;
        }
        if (!outHandles.empty()) outHandles[i] = cmd.handle;
        break;
      }

      case PhysicsCommandKind::AddImpulse: {
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        bi.AddImpulse(slot.joltId, JPH::Vec3(cmd.impulse[0], cmd.impulse[1], cmd.impulse[2]));
        if (slot.inBroadPhase) slot.wasActiveLastStep = true;
        slot.forceEmitNextStep = true;
        if (!outHandles.empty()) outHandles[i] = cmd.handle;
        break;
      }

      case PhysicsCommandKind::Teleport: {
        Impl::SlotEntry& slot = impl_->slots[cmd.handle.slot];
        std::array<float, 4> q{};
        (void)tryNormalizeQuat(cmd.rotation, q);
        const bool activate = slot.inBroadPhase && slot.motionType == MotionType::Dynamic;
        bi.SetPositionAndRotation(slot.joltId, JPH::RVec3(cmd.position[0], cmd.position[1], cmd.position[2]),
                                  JPH::Quat(q[0], q[1], q[2], q[3]),
                                  activate ? JPH::EActivation::Activate : JPH::EActivation::DontActivate);
        if (cmd.clearVelocity && slot.motionType == MotionType::Dynamic) {
          bi.SetLinearAndAngularVelocity(slot.joltId, JPH::Vec3::sZero(), JPH::Vec3::sZero());
        }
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
  if (!std::isfinite(fixedDt) || !(fixedDt > 0.0f)) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::InvalidArgument, "PhysicsWorld::step fixedDt must be finite and > 0."});
  }
  if (impl_->hasStepped && tickIndex <= impl_->lastTickIndex) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::Refused,
                     "PhysicsWorld::step tickIndex must strictly advance (duplicate/re-entrant tick rejected)."});
  }

  const JPH::EPhysicsUpdateError err =
      impl_->physicsSystem->Update(fixedDt, /*inCollisionSteps=*/1, impl_->tempAllocator.get(), impl_->jobSystem.get());
  if (err != JPH::EPhysicsUpdateError::None) {
    return Result<std::uint32_t, PhysicsError>::Err(
        PhysicsError{PhysicsErrorCode::SimulationError, formatUpdateError(err)});
  }

  JPH::BodyInterface& bi = impl_->physicsSystem->GetBodyInterfaceNoLock();
  impl_->lastChanges.clear();
  std::uint32_t activeDyn = 0u;

  for (std::uint32_t slotIdx = 0u; slotIdx < static_cast<std::uint32_t>(impl_->slots.size()); ++slotIdx) {
    Impl::SlotEntry& slot = impl_->slots[slotIdx];
    if (!slot.occupied) continue;

    const bool isDynamic = (slot.motionType == MotionType::Dynamic);
    const bool isActiveNow = isDynamic && slot.inBroadPhase && bi.IsActive(slot.joltId);
    if (isActiveNow) ++activeDyn;

    const bool justSlept = isDynamic && slot.wasActiveLastStep && !isActiveNow;
    const bool emit = isActiveNow || justSlept || slot.teleportedSinceLastStep || slot.forceEmitNextStep;
    if (emit) {
      JPH::RVec3 pos;
      JPH::Quat rot;
      bi.GetPositionAndRotation(slot.joltId, pos, rot);
      const JPH::Vec3 linVel = isDynamic ? bi.GetLinearVelocity(slot.joltId) : JPH::Vec3::sZero();
      const JPH::Vec3 angVel = isDynamic ? bi.GetAngularVelocity(slot.joltId) : JPH::Vec3::sZero();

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
