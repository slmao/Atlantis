#include <atlantis/runtime_capi/atlantis_runtime_capi.h>

#include "capi_error_internal.h"

#include <atlantis/physics/physics_batch.h>
#include <atlantis/physics/physics_world.h>

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <exception>
#include <memory>
#include <string>
#include <vector>

struct AtlantisPhysicsWorld {
  std::unique_ptr<atlantis::physics::PhysicsWorld> ownedWorld;
  // Non-owning pointer pointing to ownedWorld.get() (standalone) or batch->world(i) (borrowed batch wrapper).
  atlantis::physics::PhysicsWorld* world = nullptr;
  bool ownedByBatch = false;
  // Reusable scratch buffers avoid per-tick heap allocations across C ABI calls.
  std::vector<atlantis::physics::PhysicsCommand> cmdScratch;
  std::vector<atlantis::physics::PhysicsCommandV2> cmdV2Scratch;
  std::vector<atlantis::physics::PhysicsCommandV3> cmdV3Scratch;
  std::vector<atlantis::physics::BodyHandle> handleScratch;
  mutable std::vector<atlantis::physics::BodyState> stateScratch;
  mutable std::vector<atlantis::physics::PhysicsEvent> eventScratch;
  mutable std::vector<atlantis::physics::PhysicsQuery> queryScratch;
  mutable std::vector<atlantis::physics::PhysicsQueryHit> hitScratch;
  mutable std::vector<atlantis::physics::PhysicsQueryRange> rangeScratch;
  mutable std::vector<atlantis::physics::DebugLineSegment> debugLineScratch;
  std::vector<atlantis::physics::CharacterControlInput> charControlScratch;
  mutable std::vector<atlantis::physics::CharacterState> charStateScratch;
  std::vector<atlantis::physics::JointControlInput> jointControlScratch;
  mutable std::vector<atlantis::physics::JointState> jointStateScratch;
  std::vector<atlantis::physics::RagdollPartDesc> ragdollPartDescScratch;
  std::vector<atlantis::physics::RagdollPartPose> ragdollPoseScratch;
  mutable std::vector<atlantis::physics::RagdollPartState> ragdollStateScratch;
  std::vector<atlantis::physics::VehicleWheelDesc> vehicleWheelDescScratch;
  std::vector<atlantis::physics::VehicleControlInput> vehicleControlScratch;
  mutable std::vector<atlantis::physics::VehicleState> vehicleStateScratch;
  mutable std::vector<atlantis::physics::VehicleWheelState> vehicleWheelStateScratch;
};

struct AtlantisPhysicsBatch {
  std::unique_ptr<atlantis::physics::PhysicsWorldBatch> batch;
  std::vector<std::unique_ptr<AtlantisPhysicsWorld>> borrowedWrappers;
  std::vector<std::span<const std::uint8_t>> snapshotSpanScratch;
};

namespace {

static_assert(sizeof(AtlantisPhysicsWorldConfigV2) == 40u);
static_assert(sizeof(AtlantisPhysicsDeterminismInfoV1) == 128u);
static_assert(sizeof(AtlantisPhysicsBatchConfigV1) == 56u);

static_assert(sizeof(AtlantisPhysicsBodyHandle) == 16u);
static_assert(sizeof(AtlantisPhysicsWorldConfigV1) == 32u);
static_assert(sizeof(AtlantisPhysicsCommandV1) == 168u);
static_assert(sizeof(AtlantisPhysicsBodyStateV1) == 104u);
static_assert(sizeof(AtlantisPhysicsWorldStatsV1) == 32u);
static_assert(sizeof(AtlantisPhysicsCommandV2) == 184u);
static_assert(sizeof(AtlantisPhysicsQueryV1) == 120u);
static_assert(sizeof(AtlantisPhysicsQueryHitV1) == 88u);
static_assert(sizeof(AtlantisPhysicsQueryRangeV1) == 8u);
static_assert(sizeof(AtlantisPhysicsEventV1) == 136u);
static_assert(sizeof(AtlantisPhysicsShapeHandle) == 16u);
static_assert(sizeof(AtlantisPhysicsCommandV3) == 216u);
static_assert(sizeof(AtlantisPhysicsDebugDrawOptionsV1) == 16u);
static_assert(sizeof(AtlantisDebugLineV1) == 40u);
static_assert(sizeof(AtlantisPhysicsCharacterHandle) == 16u);
static_assert(sizeof(AtlantisPhysicsCharacterCreateDescV1) == 120u);
static_assert(sizeof(AtlantisPhysicsCharacterControlV1) == 88u);
static_assert(sizeof(AtlantisPhysicsCharacterTeleportV1) == 64u);
static_assert(sizeof(AtlantisPhysicsCharacterStateV1) == 216u);
static_assert(sizeof(AtlantisPhysicsJointHandle) == 16u);
static_assert(sizeof(AtlantisPhysicsJointCreateDescV1) == 256u);
static_assert(sizeof(AtlantisPhysicsJointControlV1) == 112u);
static_assert(sizeof(AtlantisPhysicsJointStateV1) == 128u);
static_assert(sizeof(AtlantisPhysicsRagdollHandle) == 16u);
static_assert(sizeof(AtlantisPhysicsRagdollPartDescV1) == 176u);
static_assert(sizeof(AtlantisPhysicsRagdollPartPoseV1) == 32u);
static_assert(sizeof(AtlantisPhysicsRagdollPartStateV1) == 112u);
static_assert(sizeof(AtlantisPhysicsVehicleHandle) == 16u);
static_assert(sizeof(AtlantisPhysicsVehicleWheelDescV1) == 160u);
static_assert(sizeof(AtlantisPhysicsVehicleDifferentialDescV1) == 24u);
static_assert(sizeof(AtlantisPhysicsVehicleAntiRollBarDescV1) == 12u);
static_assert(sizeof(AtlantisPhysicsVehicleControlV1) == 48u);
static_assert(sizeof(AtlantisPhysicsVehicleStateV1) == 96u);
static_assert(sizeof(AtlantisPhysicsVehicleWheelStateV1) == 152u);
#if INTPTR_MAX == INT64_MAX
static_assert(sizeof(AtlantisPhysicsRagdollCreateDescV1) == 32u);
static_assert(sizeof(AtlantisPhysicsRagdollControlV1) == 48u);
static_assert(sizeof(AtlantisPhysicsVehicleCreateDescV1) == 280u);
#endif

[[nodiscard]] AtlantisResult mapErrorCode(atlantis::physics::PhysicsErrorCode code) noexcept {
  switch (code) {
    case atlantis::physics::PhysicsErrorCode::InvalidArgument:
      return ATLANTIS_RESULT_INVALID_ARGUMENT;
    case atlantis::physics::PhysicsErrorCode::NotFound:
      return ATLANTIS_RESULT_NOT_FOUND;
    case atlantis::physics::PhysicsErrorCode::CapacityExceeded:
    case atlantis::physics::PhysicsErrorCode::BufferTooSmall:
    case atlantis::physics::PhysicsErrorCode::Refused:
    case atlantis::physics::PhysicsErrorCode::BackendUnavailable:
      return ATLANTIS_RESULT_REFUSED;
    case atlantis::physics::PhysicsErrorCode::SimulationError:
      return ATLANTIS_RESULT_RUNTIME_ERROR;
  }
  return ATLANTIS_RESULT_RUNTIME_ERROR;
}

[[nodiscard]] atlantis::physics::BodyHandle fromC(const AtlantisPhysicsBodyHandle& h) noexcept {
  return atlantis::physics::BodyHandle{h.world_id, h.slot, h.generation};
}

[[nodiscard]] AtlantisPhysicsBodyHandle toC(const atlantis::physics::BodyHandle& h) noexcept {
  return AtlantisPhysicsBodyHandle{h.worldId, h.slot, h.generation, 0u};
}

[[nodiscard]] atlantis::physics::ShapeHandle fromC(const AtlantisPhysicsShapeHandle& h) noexcept {
  return atlantis::physics::ShapeHandle{h.world_id, h.slot, h.generation};
}

[[nodiscard]] AtlantisPhysicsShapeHandle toC(const atlantis::physics::ShapeHandle& h) noexcept {
  return AtlantisPhysicsShapeHandle{h.worldId, h.slot, h.generation, 0u};
}

[[nodiscard]] atlantis::physics::CharacterHandle fromC(const AtlantisPhysicsCharacterHandle& h) noexcept {
  return atlantis::physics::CharacterHandle{h.world_id, h.slot, h.generation};
}

[[nodiscard]] AtlantisPhysicsCharacterHandle toC(const atlantis::physics::CharacterHandle& h) noexcept {
  return AtlantisPhysicsCharacterHandle{h.worldId, h.slot, h.generation, 0u};
}

[[nodiscard]] atlantis::physics::JointHandle fromC(const AtlantisPhysicsJointHandle& h) noexcept {
  return atlantis::physics::JointHandle{h.world_id, h.slot, h.generation};
}

[[nodiscard]] AtlantisPhysicsJointHandle toC(const atlantis::physics::JointHandle& h) noexcept {
  return AtlantisPhysicsJointHandle{h.worldId, h.slot, h.generation, 0u};
}

[[nodiscard]] atlantis::physics::RagdollHandle fromC(const AtlantisPhysicsRagdollHandle& h) noexcept {
  return atlantis::physics::RagdollHandle{h.world_id, h.slot, h.generation};
}

[[nodiscard]] AtlantisPhysicsRagdollHandle toC(const atlantis::physics::RagdollHandle& h) noexcept {
  return AtlantisPhysicsRagdollHandle{h.worldId, h.slot, h.generation, 0u};
}

[[nodiscard]] atlantis::physics::VehicleHandle fromC(const AtlantisPhysicsVehicleHandle& h) noexcept {
  return atlantis::physics::VehicleHandle{h.world_id, h.slot, h.generation};
}

[[nodiscard]] AtlantisPhysicsVehicleHandle toC(const atlantis::physics::VehicleHandle& h) noexcept {
  return AtlantisPhysicsVehicleHandle{h.worldId, h.slot, h.generation, 0u};
}

}  // namespace

extern "C" {

uint8_t atlantis_physics_is_available(void) {
  return atlantis::physics::isPhysicsBackendAvailable() ? 1u : 0u;
}

int32_t atlantis_physics_world_create(const AtlantisPhysicsWorldConfigV1* config,
                                      AtlantisPhysicsWorld** out_world) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_world == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_world must not be null");
    }
    *out_world = nullptr;
    if (config == nullptr || config->struct_size != sizeof(AtlantisPhysicsWorldConfigV1)) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsWorldConfigV1 invalid struct_size");
    }

    atlantis::physics::PhysicsWorldConfig cfg{};
    cfg.gravity = {config->gravity[0], config->gravity[1], config->gravity[2]};
    cfg.maxBodies = config->max_bodies;
    cfg.maxBodyPairs = config->max_body_pairs;
    cfg.maxContactConstraints = config->max_contact_constraints;
    cfg.tempAllocatorBytes = config->temp_allocator_bytes;

    auto created = atlantis::physics::PhysicsWorld::create(cfg);
    if (created.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(created.error().code), created.error().message);
    }

    auto holder = std::make_unique<AtlantisPhysicsWorld>();
    holder->ownedWorld = std::move(created.value());
    holder->world = holder->ownedWorld.get();
    holder->ownedByBatch = false;
    *out_world = holder.release();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_world_create");
  }
}

void atlantis_physics_world_destroy(AtlantisPhysicsWorld* world) {
  if (world == nullptr) return;
  if (world->ownedByBatch) {
    // Batch-owned world wrappers are released exclusively by atlantis_physics_batch_destroy (ADR 0395 D5).
    (void)atlantis::capi::detail::failWith(
        ATLANTIS_RESULT_REFUSED,
        "Cannot destroy a batch-owned AtlantisPhysicsWorld directly; call atlantis_physics_batch_destroy.");
    return;
  }
  delete world;
}

int32_t atlantis_physics_apply_commands(AtlantisPhysicsWorld* world,
                                        const AtlantisPhysicsCommandV1* commands,
                                        uint32_t count,
                                        AtlantisPhysicsBodyHandle* out_handles,
                                        uint32_t* out_failed_index) {
  atlantis::capi::detail::clearLastError();
  if (out_failed_index != nullptr) *out_failed_index = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (commands == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "commands must not be null when count > 0");
    }

    world->cmdScratch.resize(count);
    for (uint32_t i = 0u; i < count; ++i) {
      const AtlantisPhysicsCommandV1& src = commands[i];
      if (src.struct_size != sizeof(AtlantisPhysicsCommandV1)) {
        if (out_failed_index != nullptr) *out_failed_index = i;
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsCommandV1 invalid struct_size");
      }
      atlantis::physics::PhysicsCommand dst{};
      dst.kind = static_cast<atlantis::physics::PhysicsCommandKind>(src.kind);
      dst.handle = fromC(src.handle);
      std::memcpy(dst.entity.guid.bytes.data(), src.entity_guid.bytes, 16u);
      dst.entity.generation = src.entity_generation;
      dst.motionType = static_cast<atlantis::physics::MotionType>(src.motion_type);
      dst.allowSleep = src.allow_sleep != 0u;
      dst.enabled = src.enabled != 0u;
      dst.clearVelocity = src.clear_velocity != 0u;
      dst.mass = src.mass;
      dst.position = {src.position[0], src.position[1], src.position[2]};
      dst.rotation = {src.rotation[0], src.rotation[1], src.rotation[2], src.rotation[3]};
      dst.halfExtents = {src.half_extents[0], src.half_extents[1], src.half_extents[2]};
      dst.scale = {src.scale[0], src.scale[1], src.scale[2]};
      dst.linearVelocity = {src.linear_velocity[0], src.linear_velocity[1], src.linear_velocity[2]};
      dst.angularVelocity = {src.angular_velocity[0], src.angular_velocity[1], src.angular_velocity[2]};
      dst.impulse = {src.impulse[0], src.impulse[1], src.impulse[2]};
      dst.friction = src.friction;
      dst.restitution = src.restitution;
      dst.linearDamping = src.linear_damping;
      dst.angularDamping = src.angular_damping;
      world->cmdScratch[i] = dst;
    }

    std::span<atlantis::physics::BodyHandle> handleSpan{};
    if (out_handles != nullptr) {
      world->handleScratch.resize(count);
      handleSpan = world->handleScratch;
    }

    uint32_t failedIdx = 0u;
    auto res = world->world->applyCommands(world->cmdScratch, handleSpan, &failedIdx);
    if (res.isErr()) {
      if (out_failed_index != nullptr) *out_failed_index = failedIdx;
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }

    if (out_handles != nullptr) {
      for (uint32_t i = 0u; i < count; ++i) out_handles[i] = toC(world->handleScratch[i]);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_apply_commands");
  }
}

int32_t atlantis_physics_apply_commands_v2(AtlantisPhysicsWorld* world,
                                           const AtlantisPhysicsCommandV2* commands,
                                           uint32_t count,
                                           AtlantisPhysicsBodyHandle* out_handles,
                                           uint32_t* out_failed_index) {
  atlantis::capi::detail::clearLastError();
  if (out_failed_index != nullptr) *out_failed_index = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (commands == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "commands must not be null when count > 0");
    }

    world->cmdV2Scratch.resize(count);
    for (uint32_t i = 0u; i < count; ++i) {
      const AtlantisPhysicsCommandV2& src = commands[i];
      if (src.struct_size != sizeof(AtlantisPhysicsCommandV2)) {
        if (out_failed_index != nullptr) *out_failed_index = i;
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsCommandV2 invalid struct_size");
      }
      if (src.reserved != 0u) {
        if (out_failed_index != nullptr) *out_failed_index = i;
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsCommandV2 reserved must be 0");
      }
      atlantis::physics::PhysicsCommandV2 dst{};
      dst.kind = static_cast<atlantis::physics::PhysicsCommandKind>(src.kind);
      dst.handle = fromC(src.handle);
      std::memcpy(dst.entity.guid.bytes.data(), src.entity_guid.bytes, 16u);
      dst.entity.generation = src.entity_generation;
      dst.motionType = static_cast<atlantis::physics::MotionType>(src.motion_type);
      dst.shapeKind = static_cast<atlantis::physics::ShapeKind>(src.shape_kind);
      dst.motionQuality = static_cast<atlantis::physics::MotionQuality>(src.motion_quality);
      dst.allowSleep = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_ALLOW_SLEEP) != 0u;
      dst.enabled = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_ENABLED) != 0u;
      dst.clearVelocity = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_CLEAR_VELOCITY) != 0u;
      dst.isTrigger = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_IS_TRIGGER) != 0u;
      dst.setLinearVelocity = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_SET_LINEAR_VELOCITY) != 0u;
      dst.setAngularVelocity = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_SET_ANGULAR_VELOCITY) != 0u;
      dst.layerBits = src.layer_bits;
      dst.collisionMask = src.collision_mask;
      dst.tagId = src.tag_id;
      dst.colliderId = src.collider_id;
      dst.mass = src.mass;
      dst.gravityFactor = src.gravity_factor;
      dst.friction = src.friction;
      dst.restitution = src.restitution;
      dst.linearDamping = src.linear_damping;
      dst.angularDamping = src.angular_damping;
      dst.position = {src.position[0], src.position[1], src.position[2]};
      dst.rotation = {src.rotation[0], src.rotation[1], src.rotation[2], src.rotation[3]};
      dst.shapeParams = {src.shape_params[0], src.shape_params[1], src.shape_params[2]};
      dst.scale = {src.scale[0], src.scale[1], src.scale[2]};
      dst.linearVelocity = {src.linear_velocity[0], src.linear_velocity[1], src.linear_velocity[2]};
      dst.angularVelocity = {src.angular_velocity[0], src.angular_velocity[1], src.angular_velocity[2]};
      dst.vectorParam = {src.vector_param[0], src.vector_param[1], src.vector_param[2]};
      world->cmdV2Scratch[i] = dst;
    }

    std::span<atlantis::physics::BodyHandle> handleSpan{};
    if (out_handles != nullptr) {
      world->handleScratch.resize(count);
      handleSpan = world->handleScratch;
    }

    uint32_t failedIdx = 0u;
    auto res = world->world->applyCommandsV2(world->cmdV2Scratch, handleSpan, &failedIdx);
    if (res.isErr()) {
      if (out_failed_index != nullptr) *out_failed_index = failedIdx;
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }

    if (out_handles != nullptr) {
      for (uint32_t i = 0u; i < count; ++i) out_handles[i] = toC(world->handleScratch[i]);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_apply_commands_v2");
  }
}

int32_t atlantis_physics_step(AtlantisPhysicsWorld* world, float fixed_dt, uint64_t tick_index) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    auto res = world->world->step(fixed_dt, tick_index);
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_step");
  }
}

int32_t atlantis_physics_read_changes(const AtlantisPhysicsWorld* world,
                                      AtlantisPhysicsBodyStateV1* out_states,
                                      uint32_t capacity,
                                      uint32_t* out_count,
                                      uint32_t* out_required) {
  atlantis::capi::detail::clearLastError();
  if (out_count != nullptr) *out_count = 0u;
  if (out_required != nullptr) *out_required = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (capacity > 0u && out_states == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_states must not be null when capacity > 0");
    }

    world->stateScratch.resize(capacity);
    uint32_t required = 0u;
    auto res = world->world->readChanges(
        capacity > 0u ? std::span<atlantis::physics::BodyState>(world->stateScratch.data(), capacity)
                      : std::span<atlantis::physics::BodyState>{},
        &required);
    if (out_required != nullptr) *out_required = required;
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }

    const uint32_t count = res.value();
    for (uint32_t i = 0u; i < count; ++i) {
      const atlantis::physics::BodyState& src = world->stateScratch[i];
      AtlantisPhysicsBodyStateV1 dst{};
      dst.handle = toC(src.handle);
      std::memcpy(dst.entity_guid.bytes, src.entity.guid.bytes.data(), 16u);
      dst.entity_generation = src.entity.generation;
      dst.position[0] = src.position[0];
      dst.position[1] = src.position[1];
      dst.position[2] = src.position[2];
      dst.rotation[0] = src.rotation[0];
      dst.rotation[1] = src.rotation[1];
      dst.rotation[2] = src.rotation[2];
      dst.rotation[3] = src.rotation[3];
      dst.linear_velocity[0] = src.linearVelocity[0];
      dst.linear_velocity[1] = src.linearVelocity[1];
      dst.linear_velocity[2] = src.linearVelocity[2];
      dst.angular_velocity[0] = src.angularVelocity[0];
      dst.angular_velocity[1] = src.angularVelocity[1];
      dst.angular_velocity[2] = src.angularVelocity[2];
      dst.flags = src.flags;
      dst.reserved = 0u;
      dst.reserved2 = 0u;
      out_states[i] = dst;
    }
    if (out_count != nullptr) *out_count = count;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_read_changes");
  }
}

int32_t atlantis_physics_read_events(const AtlantisPhysicsWorld* world,
                                     AtlantisPhysicsEventV1* out_events,
                                     uint32_t capacity,
                                     uint32_t* out_count,
                                     uint32_t* out_required) {
  atlantis::capi::detail::clearLastError();
  if (out_count != nullptr) *out_count = 0u;
  if (out_required != nullptr) *out_required = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (capacity > 0u && out_events == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_events must not be null when capacity > 0");
    }

    world->eventScratch.resize(capacity);
    uint32_t required = 0u;
    auto res = world->world->readEvents(
        capacity > 0u ? std::span<atlantis::physics::PhysicsEvent>(world->eventScratch.data(), capacity)
                      : std::span<atlantis::physics::PhysicsEvent>{},
        &required);
    if (out_required != nullptr) *out_required = required;
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }

    const uint32_t count = res.value();
    for (uint32_t i = 0u; i < count; ++i) {
      const atlantis::physics::PhysicsEvent& src = world->eventScratch[i];
      AtlantisPhysicsEventV1 dst{};
      dst.kind = static_cast<uint32_t>(src.kind);
      dst.flags = src.flags;
      dst.body_a = toC(src.bodyA);
      dst.body_b = toC(src.bodyB);
      std::memcpy(dst.entity_a_guid.bytes, src.entityA.guid.bytes.data(), 16u);
      dst.entity_a_generation = src.entityA.generation;
      std::memcpy(dst.entity_b_guid.bytes, src.entityB.guid.bytes.data(), 16u);
      dst.entity_b_generation = src.entityB.generation;
      dst.tag_id_a = src.tagIdA;
      dst.tag_id_b = src.tagIdB;
      dst.collider_id_a = src.colliderIdA;
      dst.collider_id_b = src.colliderIdB;
      dst.contact_point[0] = src.contactPoint[0];
      dst.contact_point[1] = src.contactPoint[1];
      dst.contact_point[2] = src.contactPoint[2];
      dst.contact_normal[0] = src.contactNormal[0];
      dst.contact_normal[1] = src.contactNormal[1];
      dst.contact_normal[2] = src.contactNormal[2];
      dst.penetration_depth = src.penetrationDepth;
      dst.normal_impulse = src.normalImpulse;
      out_events[i] = dst;
    }
    if (out_count != nullptr) *out_count = count;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_read_events");
  }
}

int32_t atlantis_physics_query_batch(const AtlantisPhysicsWorld* world,
                                     const AtlantisPhysicsQueryV1* queries,
                                     uint32_t query_count,
                                     AtlantisPhysicsQueryHitV1* out_hits,
                                     uint32_t hit_capacity,
                                     AtlantisPhysicsQueryRangeV1* out_ranges,
                                     uint32_t* out_hit_count,
                                     uint32_t* out_required_hits) {
  atlantis::capi::detail::clearLastError();
  if (out_hit_count != nullptr) *out_hit_count = 0u;
  if (out_required_hits != nullptr) *out_required_hits = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (query_count == 0u) return ATLANTIS_RESULT_OK;
    if (queries == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "queries must not be null when query_count > 0");
    }
    if (hit_capacity > 0u && out_hits == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_hits must not be null when hit_capacity > 0");
    }

    world->queryScratch.resize(query_count);
    for (uint32_t i = 0u; i < query_count; ++i) {
      const AtlantisPhysicsQueryV1& src = queries[i];
      if (src.struct_size != sizeof(AtlantisPhysicsQueryV1)) {
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsQueryV1 invalid struct_size");
      }
      if (src.reserved != 0u) {
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsQueryV1 reserved must be 0");
      }
      atlantis::physics::PhysicsQuery dst{};
      dst.kind = static_cast<atlantis::physics::PhysicsQueryKind>(src.kind);
      dst.layerMask = src.layer_mask;
      dst.flags = src.flags;
      dst.maxHits = src.max_hits;
      dst.maxDistance = src.max_distance;
      dst.ignoreBody = fromC(src.ignore_body);
      std::memcpy(dst.ignoreEntity.guid.bytes.data(), src.ignore_entity_guid.bytes, 16u);
      dst.ignoreEntity.generation = src.ignore_entity_generation;
      dst.origin = {src.origin[0], src.origin[1], src.origin[2]};
      dst.direction = {src.direction[0], src.direction[1], src.direction[2]};
      dst.rotation = {src.rotation[0], src.rotation[1], src.rotation[2], src.rotation[3]};
      dst.shapeParams = {src.shape_params[0], src.shape_params[1], src.shape_params[2]};
      world->queryScratch[i] = dst;
    }

    world->hitScratch.resize(hit_capacity);
    std::span<atlantis::physics::PhysicsQueryRange> rangeSpan{};
    if (out_ranges != nullptr) {
      world->rangeScratch.resize(query_count);
      rangeSpan = world->rangeScratch;
    }

    uint32_t required = 0u;
    auto res = world->world->queryBatch(
        world->queryScratch,
        hit_capacity > 0u ? std::span<atlantis::physics::PhysicsQueryHit>(world->hitScratch.data(), hit_capacity)
                          : std::span<atlantis::physics::PhysicsQueryHit>{},
        rangeSpan, &required);
    if (out_required_hits != nullptr) *out_required_hits = required;
    if (out_ranges != nullptr) {
      for (uint32_t i = 0u; i < query_count; ++i) {
        out_ranges[i] = AtlantisPhysicsQueryRangeV1{world->rangeScratch[i].offset, world->rangeScratch[i].count};
      }
    }
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }

    const uint32_t count = res.value();
    for (uint32_t i = 0u; i < count; ++i) {
      const atlantis::physics::PhysicsQueryHit& src = world->hitScratch[i];
      AtlantisPhysicsQueryHitV1 dst{};
      dst.query_index = src.queryIndex;
      dst.flags = src.flags;
      dst.body = toC(src.body);
      std::memcpy(dst.entity_guid.bytes, src.entity.guid.bytes.data(), 16u);
      dst.entity_generation = src.entity.generation;
      dst.collider_id = src.colliderId;
      dst.tag_id = src.tagId;
      dst.sub_shape_id = src.subShapeId;
      dst.distance = src.distance;
      dst.point[0] = src.point[0];
      dst.point[1] = src.point[1];
      dst.point[2] = src.point[2];
      dst.normal[0] = src.normal[0];
      dst.normal[1] = src.normal[1];
      dst.normal[2] = src.normal[2];
      out_hits[i] = dst;
    }
    if (out_hit_count != nullptr) *out_hit_count = count;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_query_batch");
  }
}

int32_t atlantis_physics_world_get_stats(const AtlantisPhysicsWorld* world,
                                         AtlantisPhysicsWorldStatsV1* out_stats) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (out_stats == nullptr || out_stats->struct_size != sizeof(AtlantisPhysicsWorldStatsV1)) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsWorldStatsV1 invalid struct_size");
    }
    const atlantis::physics::PhysicsWorldStats s = world->world->stats();
    out_stats->live_bodies = s.liveBodies;
    out_stats->active_dynamic_bodies = s.activeDynamicBodies;
    out_stats->max_bodies = s.maxBodies;
    out_stats->temp_allocator_bytes = s.tempAllocatorBytes;
    out_stats->reserved = 0u;
    out_stats->step_count = s.stepCount;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_world_get_stats");
  }
}

int32_t atlantis_physics_cook_shape(const AtlantisPhysicsShapeCookDescV1* desc,
                                    uint8_t* out_blob,
                                    uint32_t capacity,
                                    uint32_t* out_size,
                                    uint32_t* out_required) {
  atlantis::capi::detail::clearLastError();
  if (out_size != nullptr) *out_size = 0u;
  if (out_required != nullptr) *out_required = 0u;
  try {
    if (desc == nullptr || desc->struct_size != sizeof(AtlantisPhysicsShapeCookDescV1)) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsShapeCookDescV1 invalid struct_size");
    }
    if (desc->reserved != 0u) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsShapeCookDescV1 reserved must be 0");
    }
    if (capacity > 0u && out_blob == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_blob must not be null when capacity > 0");
    }

    atlantis::physics::ShapeCookDesc cook{};
    cook.kind = static_cast<atlantis::physics::ShapeKind>(desc->shape_kind);
    if (desc->vertex_float_count > 0u) {
      if (desc->vertices_xyz == nullptr) {
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "vertices_xyz is null");
      }
      cook.verticesXyz = std::span<const float>(desc->vertices_xyz, desc->vertex_float_count);
    }
    if (desc->index_count > 0u) {
      if (desc->indices == nullptr) {
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "indices is null");
      }
      cook.indices = std::span<const std::uint32_t>(desc->indices, desc->index_count);
    }
    if (desc->height_sample_count > 0u) {
      if (desc->height_samples == nullptr) {
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "height_samples is null");
      }
      const std::size_t n =
          static_cast<std::size_t>(desc->height_sample_count) * static_cast<std::size_t>(desc->height_sample_count);
      cook.heightSamples = std::span<const float>(desc->height_samples, n);
    }
    cook.heightOffset = {desc->height_offset[0], desc->height_offset[1], desc->height_offset[2]};
    cook.heightScale = {desc->height_scale[0], desc->height_scale[1], desc->height_scale[2]};
    cook.heightSampleCount = desc->height_sample_count;
    cook.heightBlockSize = desc->height_block_size;
    cook.convexHullMaxError = desc->convex_hull_max_error;
    cook.simplifyTargetRatio = desc->simplify_target_ratio;
    std::memcpy(cook.sourceContentSha256.data(), desc->source_content_sha256, 32u);
    std::memcpy(cook.configSha256.data(), desc->config_sha256, 32u);

    std::vector<atlantis::physics::SubShapeCookDesc> children;
    if (desc->compound_child_count > 0u) {
      if (desc->compound_children == nullptr) {
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "compound_children is null");
      }
      children.resize(desc->compound_child_count);
      for (uint32_t i = 0u; i < desc->compound_child_count; ++i) {
        const AtlantisPhysicsSubShapeDescV1& src = desc->compound_children[i];
        if (src.struct_size != sizeof(AtlantisPhysicsSubShapeDescV1) || src.reserved != 0u) {
          return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                  "AtlantisPhysicsSubShapeDescV1 invalid struct_size or reserved");
        }
        atlantis::physics::SubShapeCookDesc dst{};
        dst.kind = static_cast<atlantis::physics::ShapeKind>(src.shape_kind);
        dst.subColliderId = src.sub_collider_id;
        dst.localPosition = {src.local_position[0], src.local_position[1], src.local_position[2]};
        dst.localRotation = {src.local_rotation[0], src.local_rotation[1], src.local_rotation[2],
                             src.local_rotation[3]};
        dst.localScale = {src.local_scale[0], src.local_scale[1], src.local_scale[2]};
        dst.shapeParams = {src.shape_params[0], src.shape_params[1], src.shape_params[2]};
        if (src.cooked_blob_size > 0u) {
          if (src.cooked_blob == nullptr) {
            return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                    "SubShape cooked_blob is null with non-zero size");
          }
          dst.cookedBlob = std::span<const std::uint8_t>(src.cooked_blob, src.cooked_blob_size);
        }
        children[i] = dst;
      }
      cook.compoundChildren = children;
    }

    auto blobRes = atlantis::physics::cookShapeToBlob(cook);
    if (blobRes.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(blobRes.error().code), blobRes.error().message);
    }
    const std::vector<std::uint8_t>& blob = blobRes.value();
    const uint32_t required = static_cast<uint32_t>(blob.size());
    if (out_required != nullptr) *out_required = required;
    if (capacity < required) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_REFUSED,
                                              "Output buffer capacity is smaller than cooked .aphysshape size");
    }
    std::memcpy(out_blob, blob.data(), blob.size());
    if (out_size != nullptr) *out_size = required;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_cook_shape");
  }
}

int32_t atlantis_physics_shape_create_from_blob(AtlantisPhysicsWorld* world,
                                                const uint8_t* blob,
                                                uint32_t blob_size,
                                                AtlantisPhysicsShapeHandle* out_shape) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_shape == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_shape must not be null");
    }
    *out_shape = AtlantisPhysicsShapeHandle{};
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (blob == nullptr || blob_size == 0u) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "blob must be non-empty");
    }
    auto res = world->world->createShapeFromBlob(std::span<const std::uint8_t>(blob, blob_size));
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    *out_shape = toC(res.value());
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_shape_create_from_blob");
  }
}

int32_t atlantis_physics_shape_destroy(AtlantisPhysicsWorld* world, AtlantisPhysicsShapeHandle shape) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    auto res = world->world->destroyShape(fromC(shape));
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_shape_destroy");
  }
}

int32_t atlantis_physics_apply_commands_v3(AtlantisPhysicsWorld* world,
                                           const AtlantisPhysicsCommandV3* commands,
                                           uint32_t count,
                                           AtlantisPhysicsBodyHandle* out_handles,
                                           uint32_t* out_failed_index) {
  atlantis::capi::detail::clearLastError();
  if (out_failed_index != nullptr) *out_failed_index = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (commands == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "commands must not be null when count > 0");
    }

    world->cmdV3Scratch.resize(count);
    for (uint32_t i = 0u; i < count; ++i) {
      const AtlantisPhysicsCommandV3& src = commands[i];
      if (src.struct_size != sizeof(AtlantisPhysicsCommandV3)) {
        if (out_failed_index != nullptr) *out_failed_index = i;
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsCommandV3 invalid struct_size");
      }
      if (src.reserved != 0u || src.reserved2 != 0u) {
        if (out_failed_index != nullptr) *out_failed_index = i;
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsCommandV3 reserved fields must be 0");
      }
      atlantis::physics::PhysicsCommandV3 dst{};
      dst.kind = static_cast<atlantis::physics::PhysicsCommandKind>(src.kind);
      dst.handle = fromC(src.handle);
      std::memcpy(dst.entity.guid.bytes.data(), src.entity_guid.bytes, 16u);
      dst.entity.generation = src.entity_generation;
      dst.shapeHandle = fromC(src.shape_handle);
      dst.motionType = static_cast<atlantis::physics::MotionType>(src.motion_type);
      dst.shapeKind = static_cast<atlantis::physics::ShapeKind>(src.shape_kind);
      dst.motionQuality = static_cast<atlantis::physics::MotionQuality>(src.motion_quality);
      dst.allowSleep = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_ALLOW_SLEEP) != 0u;
      dst.enabled = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_ENABLED) != 0u;
      dst.clearVelocity = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_CLEAR_VELOCITY) != 0u;
      dst.isTrigger = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_IS_TRIGGER) != 0u;
      dst.setLinearVelocity = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_SET_LINEAR_VELOCITY) != 0u;
      dst.setAngularVelocity = (src.flags & ATLANTIS_PHYSICS_CMD_V2_FLAG_SET_ANGULAR_VELOCITY) != 0u;
      dst.layerBits = src.layer_bits;
      dst.collisionMask = src.collision_mask;
      dst.tagId = src.tag_id;
      dst.colliderId = src.collider_id;
      dst.mass = src.mass;
      dst.gravityFactor = src.gravity_factor;
      dst.friction = src.friction;
      dst.restitution = src.restitution;
      dst.linearDamping = src.linear_damping;
      dst.angularDamping = src.angular_damping;
      dst.position = {src.position[0], src.position[1], src.position[2]};
      dst.rotation = {src.rotation[0], src.rotation[1], src.rotation[2], src.rotation[3]};
      dst.localCenter = {src.local_center[0], src.local_center[1], src.local_center[2]};
      dst.shapeParams = {src.shape_params[0], src.shape_params[1], src.shape_params[2]};
      dst.scale = {src.scale[0], src.scale[1], src.scale[2]};
      dst.linearVelocity = {src.linear_velocity[0], src.linear_velocity[1], src.linear_velocity[2]};
      dst.angularVelocity = {src.angular_velocity[0], src.angular_velocity[1], src.angular_velocity[2]};
      dst.vectorParam = {src.vector_param[0], src.vector_param[1], src.vector_param[2]};
      world->cmdV3Scratch[i] = dst;
    }

    std::span<atlantis::physics::BodyHandle> handleSpan{};
    if (out_handles != nullptr) {
      world->handleScratch.resize(count);
      handleSpan = world->handleScratch;
    }

    uint32_t failedIdx = 0u;
    auto res = world->world->applyCommandsV3(world->cmdV3Scratch, handleSpan, &failedIdx);
    if (res.isErr()) {
      if (out_failed_index != nullptr) *out_failed_index = failedIdx;
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    if (out_handles != nullptr) {
      for (uint32_t i = 0u; i < count; ++i) out_handles[i] = toC(world->handleScratch[i]);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_apply_commands_v3");
  }
}

int32_t atlantis_physics_extract_debug_lines(const AtlantisPhysicsWorld* world,
                                             const AtlantisPhysicsDebugDrawOptionsV1* options,
                                             AtlantisDebugLineV1* out_lines,
                                             uint32_t capacity,
                                             uint32_t* out_count,
                                             uint32_t* out_required) {
  atlantis::capi::detail::clearLastError();
  if (out_count != nullptr) *out_count = 0u;
  if (out_required != nullptr) *out_required = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (capacity > 0u && out_lines == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_lines must not be null when capacity > 0");
    }
    atlantis::physics::DebugDrawOptions opts{};
    if (options != nullptr) {
      if (options->struct_size != sizeof(AtlantisPhysicsDebugDrawOptionsV1) || options->reserved != 0u) {
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsDebugDrawOptionsV1 invalid struct_size or reserved");
      }
      opts.flags = options->flags;
      opts.maxSegments = options->max_segments;
    }

    world->debugLineScratch.resize(capacity);
    uint32_t required = 0u;
    auto res = world->world->extractDebugSegments(
        opts,
        capacity > 0u ? std::span<atlantis::physics::DebugLineSegment>(world->debugLineScratch.data(), capacity)
                      : std::span<atlantis::physics::DebugLineSegment>{},
        &required);
    if (out_required != nullptr) *out_required = required;
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }

    const uint32_t count = res.value();
    for (uint32_t i = 0u; i < count; ++i) {
      const atlantis::physics::DebugLineSegment& src = world->debugLineScratch[i];
      AtlantisDebugLineV1 dst{};
      dst.a[0] = src.a[0];
      dst.a[1] = src.a[1];
      dst.a[2] = src.a[2];
      dst.b[0] = src.b[0];
      dst.b[1] = src.b[1];
      dst.b[2] = src.b[2];
      dst.color[0] = src.color[0];
      dst.color[1] = src.color[1];
      dst.color[2] = src.color[2];
      dst.color[3] = src.color[3];
      out_lines[i] = dst;
    }
    if (out_count != nullptr) *out_count = count;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_extract_debug_lines");
  }
}

int32_t atlantis_physics_character_create(AtlantisPhysicsWorld* world,
                                          const AtlantisPhysicsCharacterCreateDescV1* desc,
                                          AtlantisPhysicsCharacterHandle* out_character) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_character == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_character must not be null");
    }
    *out_character = AtlantisPhysicsCharacterHandle{};
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (desc == nullptr || desc->struct_size != sizeof(AtlantisPhysicsCharacterCreateDescV1)) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsCharacterCreateDescV1 invalid struct_size");
    }
    if (desc->reserved != 0u) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsCharacterCreateDescV1 reserved must be 0");
    }

    atlantis::physics::CharacterCreateDesc d{};
    std::memcpy(d.entity.guid.bytes.data(), desc->entity.bytes, 16u);
    d.entity.generation = desc->entity_generation;
    d.position = {desc->position[0], desc->position[1], desc->position[2]};
    d.rotation = {desc->rotation[0], desc->rotation[1], desc->rotation[2], desc->rotation[3]};
    d.radius = desc->radius;
    d.height = desc->height;
    d.mass = desc->mass;
    d.maxStrength = desc->max_strength;
    d.maxSlopeRadians = desc->max_slope_radians;
    d.maxStepHeight = desc->max_step_height;
    d.stickToFloorStepDown = desc->stick_to_floor_step_down;
    d.characterPadding = desc->character_padding;
    d.predictiveContactDistance = desc->predictive_contact_distance;
    d.penetrationRecoverySpeed = desc->penetration_recovery_speed;
    d.layerBits = desc->layer_bits;
    d.collisionMask = desc->collision_mask;
    d.tagId = desc->tag_id;
    d.colliderId = desc->collider_id;
    d.flags = desc->flags;

    auto res = world->world->createCharacter(d);
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    *out_character = toC(res.value());
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_character_create");
  }
}

int32_t atlantis_physics_character_destroy(AtlantisPhysicsWorld* world, AtlantisPhysicsCharacterHandle character) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    auto res = world->world->destroyCharacter(fromC(character));
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_character_destroy");
  }
}

int32_t atlantis_physics_character_set_controls(AtlantisPhysicsWorld* world,
                                                const AtlantisPhysicsCharacterControlV1* controls,
                                                uint32_t count,
                                                uint32_t* out_failed_index) {
  atlantis::capi::detail::clearLastError();
  if (out_failed_index != nullptr) *out_failed_index = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (controls == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "controls must not be null when count > 0");
    }

    world->charControlScratch.resize(count);
    for (uint32_t i = 0u; i < count; ++i) {
      const AtlantisPhysicsCharacterControlV1& src = controls[i];
      if (src.struct_size != sizeof(AtlantisPhysicsCharacterControlV1)) {
        if (out_failed_index != nullptr) *out_failed_index = i;
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsCharacterControlV1 invalid struct_size");
      }
      if (src.reserved != 0u) {
        if (out_failed_index != nullptr) *out_failed_index = i;
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsCharacterControlV1 reserved must be 0");
      }
      atlantis::physics::CharacterControlInput dst{};
      dst.character = fromC(src.character);
      dst.desiredVelocity = {src.desired_velocity[0], src.desired_velocity[1], src.desired_velocity[2]};
      dst.rootMotionDelta = {src.root_motion_delta[0], src.root_motion_delta[1], src.root_motion_delta[2]};
      dst.facingRotation = {src.facing_rotation[0], src.facing_rotation[1], src.facing_rotation[2],
                            src.facing_rotation[3]};
      dst.gravityFactor = src.gravity_factor;
      dst.airControl = src.air_control;
      dst.jumpSpeed = src.jump_speed;
      dst.coyoteTime = src.coyote_time;
      dst.jumpBufferTime = src.jump_buffer_time;
      dst.flags = src.flags;
      world->charControlScratch[i] = dst;
    }

    uint32_t failedIdx = 0u;
    auto res = world->world->setCharacterControls(world->charControlScratch, &failedIdx);
    if (res.isErr()) {
      if (out_failed_index != nullptr) *out_failed_index = failedIdx;
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_character_set_controls");
  }
}

int32_t atlantis_physics_character_teleport(AtlantisPhysicsWorld* world,
                                            const AtlantisPhysicsCharacterTeleportV1* teleport) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (teleport == nullptr || teleport->struct_size != sizeof(AtlantisPhysicsCharacterTeleportV1)) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsCharacterTeleportV1 invalid struct_size");
    }
    atlantis::physics::CharacterTeleportDesc dst{};
    dst.character = fromC(teleport->character);
    dst.position = {teleport->position[0], teleport->position[1], teleport->position[2]};
    dst.rotation = {teleport->rotation[0], teleport->rotation[1], teleport->rotation[2], teleport->rotation[3]};
    dst.linearVelocity = {teleport->linear_velocity[0], teleport->linear_velocity[1], teleport->linear_velocity[2]};
    dst.flags = teleport->flags;
    auto res = world->world->teleportCharacter(dst);
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_character_teleport");
  }
}

int32_t atlantis_physics_character_read_states(const AtlantisPhysicsWorld* world,
                                               AtlantisPhysicsCharacterStateV1* out_states,
                                               uint32_t capacity,
                                               uint32_t* out_count,
                                               uint32_t* out_required) {
  atlantis::capi::detail::clearLastError();
  if (out_count != nullptr) *out_count = 0u;
  if (out_required != nullptr) *out_required = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (capacity > 0u && out_states == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_states must not be null when capacity > 0");
    }

    world->charStateScratch.resize(capacity);
    uint32_t required = 0u;
    auto res = world->world->readCharacterStates(
        capacity > 0u ? std::span<atlantis::physics::CharacterState>(world->charStateScratch.data(), capacity)
                      : std::span<atlantis::physics::CharacterState>{},
        &required);
    if (out_required != nullptr) *out_required = required;
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }

    const uint32_t count = res.value();
    for (uint32_t i = 0u; i < count; ++i) {
      const atlantis::physics::CharacterState& src = world->charStateScratch[i];
      AtlantisPhysicsCharacterStateV1 dst{};
      dst.struct_size = sizeof(AtlantisPhysicsCharacterStateV1);
      dst.ground_state = static_cast<uint32_t>(src.groundState);
      dst.entity_generation = src.entity.generation;
      dst.ground_entity_generation = src.groundEntity.generation;
      std::memcpy(dst.entity.bytes, src.entity.guid.bytes.data(), 16u);
      std::memcpy(dst.ground_entity.bytes, src.groundEntity.guid.bytes.data(), 16u);
      dst.character = toC(src.character);
      dst.inner_body = toC(src.innerBody);
      dst.ground_body = toC(src.groundBody);
      dst.position[0] = src.position[0];
      dst.position[1] = src.position[1];
      dst.position[2] = src.position[2];
      dst.flags = src.flags;
      dst.rotation[0] = src.rotation[0];
      dst.rotation[1] = src.rotation[1];
      dst.rotation[2] = src.rotation[2];
      dst.rotation[3] = src.rotation[3];
      dst.linear_velocity[0] = src.linearVelocity[0];
      dst.linear_velocity[1] = src.linearVelocity[1];
      dst.linear_velocity[2] = src.linearVelocity[2];
      dst.reserved0 = 0u;
      dst.actual_displacement[0] = src.actualDisplacement[0];
      dst.actual_displacement[1] = src.actualDisplacement[1];
      dst.actual_displacement[2] = src.actualDisplacement[2];
      dst.reserved1 = 0u;
      dst.ground_position[0] = src.groundPosition[0];
      dst.ground_position[1] = src.groundPosition[1];
      dst.ground_position[2] = src.groundPosition[2];
      dst.reserved2 = 0u;
      dst.ground_normal[0] = src.groundNormal[0];
      dst.ground_normal[1] = src.groundNormal[1];
      dst.ground_normal[2] = src.groundNormal[2];
      dst.reserved3 = 0u;
      dst.ground_velocity[0] = src.groundVelocity[0];
      dst.ground_velocity[1] = src.groundVelocity[1];
      dst.ground_velocity[2] = src.groundVelocity[2];
      dst.reserved4 = 0u;
      out_states[i] = dst;
    }
    if (out_count != nullptr) *out_count = count;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_character_read_states");
  }
}

int32_t atlantis_physics_joint_create(AtlantisPhysicsWorld* world,
                                      const AtlantisPhysicsJointCreateDescV1* desc,
                                      AtlantisPhysicsJointHandle* out_joint) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_joint == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_joint must not be null");
    }
    *out_joint = AtlantisPhysicsJointHandle{};
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (desc == nullptr || desc->struct_size != sizeof(AtlantisPhysicsJointCreateDescV1)) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsJointCreateDescV1 invalid struct_size");
    }
    if (desc->reserved[0] != 0u || desc->reserved[1] != 0u || desc->reserved2 != 0u) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsJointCreateDescV1 reserved fields must be 0");
    }

    atlantis::physics::JointCreateDesc d{};
    d.kind = static_cast<atlantis::physics::JointKind>(desc->kind);
    d.space = static_cast<atlantis::physics::JointSpace>(desc->space);
    d.flags = desc->flags;
    d.bodyA = fromC(desc->body_a);
    d.bodyB = fromC(desc->body_b);
    d.anchorA = {desc->anchor_a[0], desc->anchor_a[1], desc->anchor_a[2]};
    d.anchorB = {desc->anchor_b[0], desc->anchor_b[1], desc->anchor_b[2]};
    d.axisA = {desc->axis_a[0], desc->axis_a[1], desc->axis_a[2]};
    d.normalA = {desc->normal_a[0], desc->normal_a[1], desc->normal_a[2]};
    d.axisB = {desc->axis_b[0], desc->axis_b[1], desc->axis_b[2]};
    d.normalB = {desc->normal_b[0], desc->normal_b[1], desc->normal_b[2]};
    for (int i = 0; i < 6; ++i) {
      d.limitsMin[i] = desc->limits_min[i];
      d.limitsMax[i] = desc->limits_max[i];
      d.maxFriction[i] = desc->max_friction[i];
    }
    d.springMode = static_cast<atlantis::physics::JointSpringMode>(desc->spring_mode);
    for (int i = 0; i < 3; ++i) {
      d.springFrequency[i] = desc->spring_frequency[i];
      d.springDamping[i] = desc->spring_damping[i];
    }
    d.motorFrequency = desc->motor_frequency;
    d.motorDamping = desc->motor_damping;
    d.motorMaxForce = desc->motor_max_force;
    d.motorMaxTorque = desc->motor_max_torque;
    d.breakForce = desc->break_force;
    d.breakTorque = desc->break_torque;
    d.tagId = desc->tag_id;
    d.velocityStepsOverride = desc->velocity_steps_override;
    d.positionStepsOverride = desc->position_steps_override;

    auto res = world->world->createJoint(d);
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    *out_joint = toC(res.value());
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_joint_create");
  }
}

int32_t atlantis_physics_joint_destroy(AtlantisPhysicsWorld* world, AtlantisPhysicsJointHandle joint) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    auto res = world->world->destroyJoint(fromC(joint));
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_joint_destroy");
  }
}

int32_t atlantis_physics_joint_set_controls(AtlantisPhysicsWorld* world,
                                            const AtlantisPhysicsJointControlV1* controls,
                                            uint32_t count,
                                            uint32_t* out_failed_index) {
  atlantis::capi::detail::clearLastError();
  if (out_failed_index != nullptr) *out_failed_index = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (controls == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "controls must not be null when count > 0");
    }

    world->jointControlScratch.resize(count);
    for (uint32_t i = 0u; i < count; ++i) {
      const AtlantisPhysicsJointControlV1& src = controls[i];
      if (src.struct_size != sizeof(AtlantisPhysicsJointControlV1) || src.reserved0 != 0u) {
        if (out_failed_index != nullptr) *out_failed_index = i;
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsJointControlV1 invalid struct_size or reserved0");
      }
      atlantis::physics::JointControlInput dst{};
      dst.joint = fromC(src.joint);
      dst.flags = src.flags;
      for (int a = 0; a < 6; ++a) {
        dst.motorStates[a] = static_cast<atlantis::physics::JointMotorState>(src.motor_states[a]);
      }
      dst.springMode = static_cast<atlantis::physics::JointSpringMode>(src.spring_mode);
      dst.targetLinearVelocity = {src.target_linear_velocity[0], src.target_linear_velocity[1],
                                  src.target_linear_velocity[2]};
      dst.targetAngularScalar = src.target_angular_scalar;
      dst.targetPosition = {src.target_position[0], src.target_position[1], src.target_position[2]};
      dst.maxFrictionScalar = src.max_friction_scalar;
      dst.targetAngularVelocity = {src.target_angular_velocity[0], src.target_angular_velocity[1],
                                   src.target_angular_velocity[2]};
      dst.springFrequency = src.spring_frequency;
      dst.targetOrientation = {src.target_orientation[0], src.target_orientation[1], src.target_orientation[2],
                               src.target_orientation[3]};
      dst.limitMin = src.limit_min;
      dst.limitMax = src.limit_max;
      dst.springDamping = src.spring_damping;
      dst.motorMaxTorqueOrForce = src.motor_max_torque_or_force;
      world->jointControlScratch[i] = dst;
    }

    uint32_t failedIdx = 0u;
    auto res = world->world->setJointControls(world->jointControlScratch, &failedIdx);
    if (res.isErr()) {
      if (out_failed_index != nullptr) *out_failed_index = failedIdx;
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_joint_set_controls");
  }
}

int32_t atlantis_physics_joint_read_states(const AtlantisPhysicsWorld* world,
                                           AtlantisPhysicsJointStateV1* out_states,
                                           uint32_t capacity,
                                           uint32_t* out_count,
                                           uint32_t* out_required) {
  atlantis::capi::detail::clearLastError();
  if (out_count != nullptr) *out_count = 0u;
  if (out_required != nullptr) *out_required = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (capacity > 0u && out_states == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_states must not be null when capacity > 0");
    }

    world->jointStateScratch.resize(capacity);
    uint32_t required = 0u;
    auto res = world->world->readJointStates(
        capacity > 0u ? std::span<atlantis::physics::JointState>(world->jointStateScratch.data(), capacity)
                      : std::span<atlantis::physics::JointState>{},
        &required);
    if (out_required != nullptr) *out_required = required;
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }

    const uint32_t count = res.value();
    for (uint32_t i = 0u; i < count; ++i) {
      const atlantis::physics::JointState& src = world->jointStateScratch[i];
      AtlantisPhysicsJointStateV1 dst{};
      dst.struct_size = sizeof(AtlantisPhysicsJointStateV1);
      dst.kind = static_cast<uint32_t>(src.kind);
      dst.flags = src.flags;
      dst.tag_id = src.tagId;
      dst.joint = toC(src.joint);
      dst.body_a = toC(src.bodyA);
      dst.body_b = toC(src.bodyB);
      std::memcpy(dst.entity_a.bytes, src.entityA.guid.bytes.data(), 16u);
      std::memcpy(dst.entity_b.bytes, src.entityB.guid.bytes.data(), 16u);
      dst.entity_a_generation = src.entityA.generation;
      dst.entity_b_generation = src.entityB.generation;
      dst.current_angle = src.currentAngle;
      dst.current_distance = src.currentDistance;
      dst.applied_force = src.appliedForce;
      dst.applied_torque = src.appliedTorque;
      out_states[i] = dst;
    }
    if (out_count != nullptr) *out_count = count;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_joint_read_states");
  }
}

int32_t atlantis_physics_ragdoll_create(AtlantisPhysicsWorld* world,
                                        const AtlantisPhysicsRagdollCreateDescV1* desc,
                                        AtlantisPhysicsRagdollHandle* out_ragdoll) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_ragdoll == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_ragdoll must not be null");
    }
    *out_ragdoll = AtlantisPhysicsRagdollHandle{};
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (desc == nullptr || desc->struct_size != sizeof(AtlantisPhysicsRagdollCreateDescV1) || desc->reserved != 0u) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsRagdollCreateDescV1 invalid struct_size or reserved");
    }
    if (desc->part_count == 0u || desc->part_count > ATLANTIS_PHYSICS_RAGDOLL_MAX_PARTS || desc->parts == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsRagdollCreateDescV1 invalid parts array");
    }

    atlantis::physics::RagdollCreateDesc d{};
    d.initialMode = static_cast<atlantis::physics::RagdollMode>(desc->initial_mode);
    d.flags = desc->flags;
    d.tagId = desc->tag_id;
    world->ragdollPartDescScratch.resize(desc->part_count);
    for (uint32_t i = 0u; i < desc->part_count; ++i) {
      const AtlantisPhysicsRagdollPartDescV1& src = desc->parts[i];
      if (src.struct_size != sizeof(AtlantisPhysicsRagdollPartDescV1) || src.reserved != 0u) {
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsRagdollPartDescV1 invalid struct_size or reserved");
      }
      atlantis::physics::RagdollPartDesc& dst = world->ragdollPartDescScratch[i];
      dst = atlantis::physics::RagdollPartDesc{};
      std::memcpy(dst.entity.guid.bytes.data(), src.entity.bytes, 16u);
      dst.entity.generation = src.entity_generation;
      dst.parentIndex = src.parent_index;
      dst.jointKind = static_cast<atlantis::physics::RagdollJointKind>(src.joint_kind);
      dst.shapeKind = static_cast<atlantis::physics::ShapeKind>(src.shape_kind);
      dst.position = {src.position[0], src.position[1], src.position[2]};
      dst.rotation = {src.rotation[0], src.rotation[1], src.rotation[2], src.rotation[3]};
      dst.shapeParams = {src.shape_params[0], src.shape_params[1], src.shape_params[2]};
      dst.mass = src.mass;
      dst.friction = src.friction;
      dst.restitution = src.restitution;
      dst.linearDamping = src.linear_damping;
      dst.angularDamping = src.angular_damping;
      dst.layerBits = src.layer_bits;
      dst.collisionMask = src.collision_mask;
      dst.jointPosition = {src.joint_position[0], src.joint_position[1], src.joint_position[2]};
      dst.jointTwistAxis = {src.joint_twist_axis[0], src.joint_twist_axis[1], src.joint_twist_axis[2]};
      dst.jointPlaneAxis = {src.joint_plane_axis[0], src.joint_plane_axis[1], src.joint_plane_axis[2]};
      dst.normalHalfConeRadians = src.normal_half_cone_radians;
      dst.planeHalfConeRadians = src.plane_half_cone_radians;
      dst.twistMinRadians = src.twist_min_radians;
      dst.twistMaxRadians = src.twist_max_radians;
      dst.motorFrequency = src.motor_frequency;
      dst.motorDamping = src.motor_damping;
      dst.motorMaxTorque = src.motor_max_torque;
    }
    d.parts = world->ragdollPartDescScratch;

    auto res = world->world->createRagdoll(d);
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    *out_ragdoll = toC(res.value());
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_ragdoll_create");
  }
}

int32_t atlantis_physics_ragdoll_destroy(AtlantisPhysicsWorld* world, AtlantisPhysicsRagdollHandle ragdoll) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    auto res = world->world->destroyRagdoll(fromC(ragdoll));
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_ragdoll_destroy");
  }
}

int32_t atlantis_physics_ragdoll_set_control(AtlantisPhysicsWorld* world,
                                             const AtlantisPhysicsRagdollControlV1* control) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (control == nullptr || control->struct_size != sizeof(AtlantisPhysicsRagdollControlV1) ||
        control->reserved != 0u) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsRagdollControlV1 invalid struct_size or reserved");
    }
    if (control->target_pose_count > 0u && control->target_poses == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "target_poses must not be null when target_pose_count > 0");
    }
    atlantis::physics::RagdollControlInput ctrl{};
    ctrl.ragdoll = fromC(control->ragdoll);
    ctrl.mode = static_cast<atlantis::physics::RagdollMode>(control->mode);
    ctrl.flags = control->flags;
    ctrl.driveDeltaTime = control->drive_delta_time;
    if (control->target_pose_count > 0u) {
      world->ragdollPoseScratch.resize(control->target_pose_count);
      for (uint32_t i = 0u; i < control->target_pose_count; ++i) {
        const AtlantisPhysicsRagdollPartPoseV1& p = control->target_poses[i];
        world->ragdollPoseScratch[i].position = {p.position[0], p.position[1], p.position[2]};
        world->ragdollPoseScratch[i].rotation = {p.rotation[0], p.rotation[1], p.rotation[2], p.rotation[3]};
      }
      ctrl.targetPoses = world->ragdollPoseScratch;
    }
    auto res = world->world->setRagdollControl(ctrl);
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_ragdoll_set_control");
  }
}

int32_t atlantis_physics_ragdoll_add_impulse(AtlantisPhysicsWorld* world,
                                             AtlantisPhysicsRagdollHandle ragdoll,
                                             int32_t part_index,
                                             const float impulse[3]) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (impulse == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "impulse must not be null");
    }
    auto res = world->world->addRagdollImpulse(fromC(ragdoll), part_index, {impulse[0], impulse[1], impulse[2]});
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_ragdoll_add_impulse");
  }
}

int32_t atlantis_physics_ragdoll_read_poses(const AtlantisPhysicsWorld* world,
                                            AtlantisPhysicsRagdollHandle ragdoll,
                                            AtlantisPhysicsRagdollPartStateV1* out_states,
                                            uint32_t capacity,
                                            uint32_t* out_count,
                                            uint32_t* out_required) {
  atlantis::capi::detail::clearLastError();
  if (out_count != nullptr) *out_count = 0u;
  if (out_required != nullptr) *out_required = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (capacity > 0u && out_states == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_states must not be null when capacity > 0");
    }
    world->ragdollStateScratch.resize(capacity);
    uint32_t required = 0u;
    auto res = world->world->readRagdollPoses(
        fromC(ragdoll),
        capacity > 0u ? std::span<atlantis::physics::RagdollPartState>(world->ragdollStateScratch.data(), capacity)
                      : std::span<atlantis::physics::RagdollPartState>{},
        &required);
    if (out_required != nullptr) *out_required = required;
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    const uint32_t count = res.value();
    for (uint32_t i = 0u; i < count; ++i) {
      const atlantis::physics::RagdollPartState& src = world->ragdollStateScratch[i];
      AtlantisPhysicsRagdollPartStateV1 dst{};
      dst.struct_size = sizeof(AtlantisPhysicsRagdollPartStateV1);
      dst.part_index = src.partIndex;
      dst.entity_generation = src.entity.generation;
      dst.ragdoll = toC(src.ragdoll);
      std::memcpy(dst.entity.bytes, src.entity.guid.bytes.data(), 16u);
      dst.position[0] = src.position[0];
      dst.position[1] = src.position[1];
      dst.position[2] = src.position[2];
      dst.flags = src.flags;
      dst.rotation[0] = src.rotation[0];
      dst.rotation[1] = src.rotation[1];
      dst.rotation[2] = src.rotation[2];
      dst.rotation[3] = src.rotation[3];
      dst.linear_velocity[0] = src.linearVelocity[0];
      dst.linear_velocity[1] = src.linearVelocity[1];
      dst.linear_velocity[2] = src.linearVelocity[2];
      dst.angular_velocity[0] = src.angularVelocity[0];
      dst.angular_velocity[1] = src.angularVelocity[1];
      dst.angular_velocity[2] = src.angularVelocity[2];
      out_states[i] = dst;
    }
    if (out_count != nullptr) *out_count = count;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_ragdoll_read_poses");
  }
}

int32_t atlantis_physics_vehicle_create(AtlantisPhysicsWorld* world,
                                        const AtlantisPhysicsVehicleCreateDescV1* desc,
                                        AtlantisPhysicsVehicleHandle* out_vehicle) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_vehicle == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_vehicle must not be null");
    }
    *out_vehicle = AtlantisPhysicsVehicleHandle{};
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (desc == nullptr || desc->struct_size != sizeof(AtlantisPhysicsVehicleCreateDescV1) || desc->reserved != 0u) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsVehicleCreateDescV1 invalid struct_size or reserved");
    }
    if (desc->wheel_count == 0u || desc->wheel_count > ATLANTIS_PHYSICS_VEHICLE_MAX_WHEELS || desc->wheels == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsVehicleCreateDescV1 invalid wheels array");
    }
    if (desc->differential_count > ATLANTIS_PHYSICS_VEHICLE_MAX_DIFFERENTIALS ||
        desc->anti_roll_bar_count > ATLANTIS_PHYSICS_VEHICLE_MAX_ANTI_ROLL_BARS) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsVehicleCreateDescV1 differential or anti-roll count out of bounds");
    }

    atlantis::physics::VehicleCreateDesc d{};
    d.chassisBody = fromC(desc->chassis_body);
    d.flags = desc->flags;
    d.tagId = desc->tag_id;
    d.up = {desc->up[0], desc->up[1], desc->up[2]};
    d.forward = {desc->forward[0], desc->forward[1], desc->forward[2]};
    d.maxPitchRollAngleRadians = desc->max_pitch_roll_angle_radians;
    d.collisionTesterKind = static_cast<atlantis::physics::VehicleCollisionTesterKind>(desc->collision_tester_kind);
    d.collisionTesterRadius = desc->collision_tester_radius;
    d.wheelCollisionMask = desc->wheel_collision_mask;
    d.engineMaxTorque = desc->engine_max_torque;
    d.engineMinRpm = desc->engine_min_rpm;
    d.engineMaxRpm = desc->engine_max_rpm;
    d.engineInertia = desc->engine_inertia;
    d.engineAngularDamping = desc->engine_angular_damping;
    d.transmissionMode = static_cast<atlantis::physics::VehicleTransmissionMode>(desc->transmission_mode);
    d.shiftUpRpm = desc->shift_up_rpm;
    d.shiftDownRpm = desc->shift_down_rpm;
    d.clutchStrength = desc->clutch_strength;
    d.switchTime = desc->switch_time;
    d.differentialLimitedSlipRatio = desc->differential_limited_slip_ratio;
    d.differentialCount = desc->differential_count;
    for (uint32_t i = 0u; i < desc->differential_count; ++i) {
      d.differentials[i] = atlantis::physics::VehicleDifferentialDesc{
          desc->differentials[i].left_wheel, desc->differentials[i].right_wheel,
          desc->differentials[i].differential_ratio, desc->differentials[i].left_right_split,
          desc->differentials[i].limited_slip_ratio, desc->differentials[i].engine_torque_ratio};
    }
    d.antiRollBarCount = desc->anti_roll_bar_count;
    for (uint32_t i = 0u; i < desc->anti_roll_bar_count; ++i) {
      d.antiRollBars[i] = atlantis::physics::VehicleAntiRollBarDesc{
          desc->anti_roll_bars[i].left_wheel, desc->anti_roll_bars[i].right_wheel,
          desc->anti_roll_bars[i].stiffness};
    }

    world->vehicleWheelDescScratch.resize(desc->wheel_count);
    for (uint32_t i = 0u; i < desc->wheel_count; ++i) {
      const AtlantisPhysicsVehicleWheelDescV1& src = desc->wheels[i];
      if (src.struct_size != sizeof(AtlantisPhysicsVehicleWheelDescV1)) {
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsVehicleWheelDescV1 invalid struct_size");
      }
      atlantis::physics::VehicleWheelDesc& dst = world->vehicleWheelDescScratch[i];
      dst = atlantis::physics::VehicleWheelDesc{};
      std::memcpy(dst.visualEntity.guid.bytes.data(), src.visual_entity.bytes, 16u);
      dst.visualEntity.generation = src.visual_entity_generation;
      dst.position = {src.position[0], src.position[1], src.position[2]};
      dst.suspensionForcePoint = {src.suspension_force_point[0], src.suspension_force_point[1],
                                  src.suspension_force_point[2]};
      dst.suspensionDirection = {src.suspension_direction[0], src.suspension_direction[1], src.suspension_direction[2]};
      dst.steeringAxis = {src.steering_axis[0], src.steering_axis[1], src.steering_axis[2]};
      dst.wheelUp = {src.wheel_up[0], src.wheel_up[1], src.wheel_up[2]};
      dst.wheelForward = {src.wheel_forward[0], src.wheel_forward[1], src.wheel_forward[2]};
      dst.suspensionMinLength = src.suspension_min_length;
      dst.suspensionMaxLength = src.suspension_max_length;
      dst.suspensionPreloadLength = src.suspension_preload_length;
      dst.suspensionFrequency = src.suspension_frequency;
      dst.suspensionDamping = src.suspension_damping;
      dst.radius = src.radius;
      dst.width = src.width;
      dst.inertia = src.inertia;
      dst.angularDamping = src.angular_damping;
      dst.maxSteerAngleRadians = src.max_steer_angle_radians;
      dst.maxBrakeTorque = src.max_brake_torque;
      dst.maxHandBrakeTorque = src.max_hand_brake_torque;
      dst.longitudinalFrictionScale = src.longitudinal_friction_scale;
      dst.lateralFrictionScale = src.lateral_friction_scale;
    }
    d.wheels = world->vehicleWheelDescScratch;

    auto res = world->world->createVehicle(d);
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    *out_vehicle = toC(res.value());
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_vehicle_create");
  }
}

int32_t atlantis_physics_vehicle_destroy(AtlantisPhysicsWorld* world, AtlantisPhysicsVehicleHandle vehicle) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    auto res = world->world->destroyVehicle(fromC(vehicle));
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_vehicle_destroy");
  }
}

int32_t atlantis_physics_vehicle_set_controls(AtlantisPhysicsWorld* world,
                                              const AtlantisPhysicsVehicleControlV1* controls,
                                              uint32_t count,
                                              uint32_t* out_failed_index) {
  atlantis::capi::detail::clearLastError();
  if (out_failed_index != nullptr) *out_failed_index = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (count == 0u) return ATLANTIS_RESULT_OK;
    if (controls == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "controls must not be null when count > 0");
    }
    world->vehicleControlScratch.resize(count);
    for (uint32_t i = 0u; i < count; ++i) {
      const AtlantisPhysicsVehicleControlV1& src = controls[i];
      if (src.struct_size != sizeof(AtlantisPhysicsVehicleControlV1)) {
        if (out_failed_index != nullptr) *out_failed_index = i;
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "AtlantisPhysicsVehicleControlV1 invalid struct_size");
      }
      atlantis::physics::VehicleControlInput dst{};
      dst.vehicle = fromC(src.vehicle);
      dst.flags = src.flags;
      dst.forward = src.forward;
      dst.right = src.right;
      dst.brake = src.brake;
      dst.handBrake = src.hand_brake;
      dst.manualGear = src.manual_gear;
      dst.clutchFriction = src.clutch_friction;
      world->vehicleControlScratch[i] = dst;
    }
    uint32_t failedIdx = 0u;
    auto res = world->world->setVehicleControls(world->vehicleControlScratch, &failedIdx);
    if (res.isErr()) {
      if (out_failed_index != nullptr) *out_failed_index = failedIdx;
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_vehicle_set_controls");
  }
}

int32_t atlantis_physics_vehicle_read_states(const AtlantisPhysicsWorld* world,
                                             AtlantisPhysicsVehicleStateV1* out_states,
                                             uint32_t capacity,
                                             uint32_t* out_count,
                                             uint32_t* out_required) {
  atlantis::capi::detail::clearLastError();
  if (out_count != nullptr) *out_count = 0u;
  if (out_required != nullptr) *out_required = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (capacity > 0u && out_states == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_states must not be null when capacity > 0");
    }
    world->vehicleStateScratch.resize(capacity);
    uint32_t required = 0u;
    auto res = world->world->readVehicleStates(
        capacity > 0u ? std::span<atlantis::physics::VehicleState>(world->vehicleStateScratch.data(), capacity)
                      : std::span<atlantis::physics::VehicleState>{},
        &required);
    if (out_required != nullptr) *out_required = required;
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    const uint32_t count = res.value();
    for (uint32_t i = 0u; i < count; ++i) {
      const atlantis::physics::VehicleState& src = world->vehicleStateScratch[i];
      AtlantisPhysicsVehicleStateV1 dst{};
      dst.struct_size = sizeof(AtlantisPhysicsVehicleStateV1);
      dst.flags = src.flags;
      dst.chassis_entity_generation = src.chassisEntity.generation;
      dst.vehicle = toC(src.vehicle);
      dst.chassis_body = toC(src.chassisBody);
      std::memcpy(dst.chassis_entity.bytes, src.chassisEntity.guid.bytes.data(), 16u);
      dst.tag_id = src.tagId;
      dst.wheel_count = src.wheelCount;
      dst.grounded_wheel_count = src.groundedWheelCount;
      dst.current_gear = src.currentGear;
      dst.speed_meters_per_second = src.speedMetersPerSecond;
      dst.forward_speed_meters_per_second = src.forwardSpeedMetersPerSecond;
      dst.engine_rpm = src.engineRpm;
      out_states[i] = dst;
    }
    if (out_count != nullptr) *out_count = count;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_vehicle_read_states");
  }
}

int32_t atlantis_physics_vehicle_read_wheel_states(const AtlantisPhysicsWorld* world,
                                                   AtlantisPhysicsVehicleHandle vehicle,
                                                   AtlantisPhysicsVehicleWheelStateV1* out_wheels,
                                                   uint32_t capacity,
                                                   uint32_t* out_count,
                                                   uint32_t* out_required) {
  atlantis::capi::detail::clearLastError();
  if (out_count != nullptr) *out_count = 0u;
  if (out_required != nullptr) *out_required = 0u;
  try {
    if (world == nullptr || !world->world) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (capacity > 0u && out_wheels == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_wheels must not be null when capacity > 0");
    }
    world->vehicleWheelStateScratch.resize(capacity);
    uint32_t required = 0u;
    auto res = world->world->readVehicleWheelStates(
        fromC(vehicle),
        capacity > 0u ? std::span<atlantis::physics::VehicleWheelState>(world->vehicleWheelStateScratch.data(), capacity)
                      : std::span<atlantis::physics::VehicleWheelState>{},
        &required);
    if (out_required != nullptr) *out_required = required;
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    const uint32_t count = res.value();
    for (uint32_t i = 0u; i < count; ++i) {
      const atlantis::physics::VehicleWheelState& src = world->vehicleWheelStateScratch[i];
      AtlantisPhysicsVehicleWheelStateV1 dst{};
      dst.struct_size = sizeof(AtlantisPhysicsVehicleWheelStateV1);
      dst.wheel_index = src.wheelIndex;
      dst.visual_entity_generation = src.visualEntity.generation;
      dst.contact_entity_generation = src.contactEntity.generation;
      dst.vehicle = toC(src.vehicle);
      std::memcpy(dst.visual_entity.bytes, src.visualEntity.guid.bytes.data(), 16u);
      std::memcpy(dst.contact_entity.bytes, src.contactEntity.guid.bytes.data(), 16u);
      dst.world_position[0] = src.worldPosition[0];
      dst.world_position[1] = src.worldPosition[1];
      dst.world_position[2] = src.worldPosition[2];
      dst.flags = src.flags;
      dst.world_rotation[0] = src.worldRotation[0];
      dst.world_rotation[1] = src.worldRotation[1];
      dst.world_rotation[2] = src.worldRotation[2];
      dst.world_rotation[3] = src.worldRotation[3];
      dst.contact_point[0] = src.contactPoint[0];
      dst.contact_point[1] = src.contactPoint[1];
      dst.contact_point[2] = src.contactPoint[2];
      dst.suspension_length = src.suspensionLength;
      dst.contact_normal[0] = src.contactNormal[0];
      dst.contact_normal[1] = src.contactNormal[1];
      dst.contact_normal[2] = src.contactNormal[2];
      dst.steer_angle_radians = src.steerAngleRadians;
      dst.rotation_angle_radians = src.rotationAngleRadians;
      dst.angular_velocity = src.angularVelocity;
      dst.longitudinal_slip = src.longitudinalSlip;
      dst.lateral_slip = src.lateralSlip;
      out_wheels[i] = dst;
    }
    if (out_count != nullptr) *out_count = count;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_vehicle_read_wheel_states");
  }
}

/* Additive 3D Physics P5 C ABI v1.45 exports (Spec 0361 R5 / ADR 0395 D5). */

namespace {

void copyFixedString(char* dst, std::size_t dstSize, const std::string& src) noexcept {
  if (dst == nullptr || dstSize == 0u) return;
  std::memset(dst, 0, dstSize);
  const std::size_t n = std::min(src.size(), dstSize - 1u);
  if (n > 0u) std::memcpy(dst, src.data(), n);
}

[[nodiscard]] bool parseWorldConfigV2(const AtlantisPhysicsWorldConfigV2* config,
                                      atlantis::physics::PhysicsWorldConfig& out,
                                      const char*& outError) noexcept {
  if (config == nullptr || config->struct_size != sizeof(AtlantisPhysicsWorldConfigV2)) {
    outError = "AtlantisPhysicsWorldConfigV2 invalid struct_size";
    return false;
  }
  if (config->reserved != 0u) {
    outError = "AtlantisPhysicsWorldConfigV2 reserved must be 0";
    return false;
  }
  out.gravity = {config->gravity[0], config->gravity[1], config->gravity[2]};
  out.maxBodies = config->max_bodies;
  out.maxBodyPairs = config->max_body_pairs;
  out.maxContactConstraints = config->max_contact_constraints;
  out.tempAllocatorBytes = config->temp_allocator_bytes;
  out.workerThreadCount = config->worker_thread_count;
  return true;
}

}  // namespace

int32_t atlantis_physics_world_create_v2(const AtlantisPhysicsWorldConfigV2* config,
                                         AtlantisPhysicsWorld** out_world) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_world == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_world must not be null");
    }
    *out_world = nullptr;
    atlantis::physics::PhysicsWorldConfig cfg{};
    const char* errMsg = nullptr;
    if (!parseWorldConfigV2(config, cfg, errMsg)) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, errMsg);
    }
    auto created = atlantis::physics::PhysicsWorld::create(cfg);
    if (created.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(created.error().code), created.error().message);
    }
    auto holder = std::make_unique<AtlantisPhysicsWorld>();
    holder->ownedWorld = std::move(created.value());
    holder->world = holder->ownedWorld.get();
    holder->ownedByBatch = false;
    *out_world = holder.release();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_world_create_v2");
  }
}

int32_t atlantis_physics_get_determinism_info(const AtlantisPhysicsWorld* world,
                                              AtlantisPhysicsDeterminismInfoV1* out_info) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_info == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_info must not be null");
    }
    if (out_info->struct_size != 0u && out_info->struct_size != sizeof(AtlantisPhysicsDeterminismInfoV1)) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsDeterminismInfoV1 invalid struct_size");
    }
    const atlantis::physics::PhysicsDeterminismInfo info =
        (world != nullptr && world->world != nullptr) ? world->world->getDeterminismInfo()
                                                      : atlantis::physics::queryBuildDeterminismInfo();
    AtlantisPhysicsDeterminismInfoV1 dst{};
    dst.struct_size = sizeof(AtlantisPhysicsDeterminismInfoV1);
    dst.jolt_version_major = info.joltVersionMajor;
    dst.jolt_version_minor = info.joltVersionMinor;
    dst.jolt_version_patch = info.joltVersionPatch;
    dst.worker_thread_count = info.workerThreadCount;
    if (info.crossPlatformDeterministic) dst.flags |= ATLANTIS_PHYSICS_DETERMINISM_FLAG_CROSS_PLATFORM;
    if (info.doublePrecision) dst.flags |= ATLANTIS_PHYSICS_DETERMINISM_FLAG_DOUBLE_PRECISION;
    copyFixedString(dst.jolt_commit_sha, sizeof(dst.jolt_commit_sha), info.joltCommitSha);
    copyFixedString(dst.compiler_id, sizeof(dst.compiler_id), info.compilerId);
    copyFixedString(dst.target_arch, sizeof(dst.target_arch), info.targetArch);
    copyFixedString(dst.build_config, sizeof(dst.build_config), info.buildConfig);
    *out_info = dst;
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_get_determinism_info");
  }
}

int32_t atlantis_physics_world_compute_digest(const AtlantisPhysicsWorld* world, uint64_t* out_digest) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_digest == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_digest must not be null");
    }
    *out_digest = 0u;
    if (world == nullptr || world->world == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    auto res = world->world->computeStateDigest();
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    *out_digest = res.value();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_world_compute_digest");
  }
}

int32_t atlantis_physics_snapshot_save(const AtlantisPhysicsWorld* world,
                                       uint8_t* out_bytes,
                                       uint32_t capacity,
                                       uint32_t* out_size,
                                       uint32_t* out_required) {
  atlantis::capi::detail::clearLastError();
  if (out_size != nullptr) *out_size = 0u;
  if (out_required != nullptr) *out_required = 0u;
  try {
    if (world == nullptr || world->world == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (capacity > 0u && out_bytes == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_bytes must not be null when capacity > 0");
    }
    uint32_t required = 0u;
    auto res = world->world->saveSnapshot(
        capacity > 0u ? std::span<std::uint8_t>(out_bytes, capacity) : std::span<std::uint8_t>{}, &required);
    if (out_required != nullptr) *out_required = required;
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    if (out_size != nullptr) *out_size = res.value();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_snapshot_save");
  }
}

int32_t atlantis_physics_snapshot_restore(AtlantisPhysicsWorld* world, const uint8_t* bytes, uint32_t size) {
  atlantis::capi::detail::clearLastError();
  try {
    if (world == nullptr || world->world == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world must not be null");
    }
    if (bytes == nullptr || size == 0u) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "snapshot bytes must be non-null and non-empty");
    }
    auto res = world->world->restoreSnapshot(std::span<const std::uint8_t>(bytes, size));
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_snapshot_restore");
  }
}

int32_t atlantis_physics_batch_create(const AtlantisPhysicsBatchConfigV1* config,
                                      AtlantisPhysicsBatch** out_batch) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_batch == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_batch must not be null");
    }
    *out_batch = nullptr;
    if (config == nullptr || config->struct_size != sizeof(AtlantisPhysicsBatchConfigV1)) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsBatchConfigV1 invalid struct_size");
    }
    if (config->reserved != 0u) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "AtlantisPhysicsBatchConfigV1 reserved must be 0");
    }
    atlantis::physics::PhysicsBatchConfig cfg{};
    cfg.worldCount = config->world_count;
    cfg.batchWorkerThreads = config->batch_worker_threads;
    const char* errMsg = nullptr;
    if (!parseWorldConfigV2(&config->world_config, cfg.worldConfig, errMsg)) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, errMsg);
    }

    auto created = atlantis::physics::PhysicsWorldBatch::create(cfg);
    if (created.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(created.error().code), created.error().message);
    }

    auto holder = std::make_unique<AtlantisPhysicsBatch>();
    holder->batch = std::move(created.value());
    const std::uint32_t n = holder->batch->worldCount();
    holder->borrowedWrappers.reserve(n);
    for (std::uint32_t i = 0u; i < n; ++i) {
      auto w = std::make_unique<AtlantisPhysicsWorld>();
      w->world = holder->batch->world(i);
      w->ownedByBatch = true;
      holder->borrowedWrappers.push_back(std::move(w));
    }
    *out_batch = holder.release();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_batch_create");
  }
}

void atlantis_physics_batch_destroy(AtlantisPhysicsBatch* batch) {
  delete batch;
}

int32_t atlantis_physics_batch_get_world(AtlantisPhysicsBatch* batch,
                                         uint32_t world_index,
                                         AtlantisPhysicsWorld** out_world) {
  atlantis::capi::detail::clearLastError();
  try {
    if (out_world == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "out_world must not be null");
    }
    *out_world = nullptr;
    if (batch == nullptr || !batch->batch) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "batch must not be null");
    }
    if (world_index >= batch->borrowedWrappers.size()) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "world_index out of range");
    }
    *out_world = batch->borrowedWrappers[world_index].get();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_batch_get_world");
  }
}

int32_t atlantis_physics_batch_step(AtlantisPhysicsBatch* batch,
                                    float fixed_dt,
                                    uint64_t tick_index,
                                    const uint8_t* active_mask,
                                    uint32_t mask_count,
                                    uint32_t* out_stepped_count) {
  atlantis::capi::detail::clearLastError();
  if (out_stepped_count != nullptr) *out_stepped_count = 0u;
  try {
    if (batch == nullptr || !batch->batch) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "batch must not be null");
    }
    if (mask_count > 0u && active_mask == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "active_mask must not be null when mask_count > 0");
    }
    const std::span<const std::uint8_t> maskSpan =
        (mask_count > 0u) ? std::span<const std::uint8_t>(active_mask, mask_count) : std::span<const std::uint8_t>{};
    auto res = batch->batch->stepBatch(fixed_dt, tick_index, maskSpan);
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    if (out_stepped_count != nullptr) *out_stepped_count = res.value();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_batch_step");
  }
}

int32_t atlantis_physics_batch_compute_digests(const AtlantisPhysicsBatch* batch,
                                               uint64_t* out_digests,
                                               uint32_t capacity,
                                               uint32_t* out_count) {
  atlantis::capi::detail::clearLastError();
  if (out_count != nullptr) *out_count = 0u;
  try {
    if (batch == nullptr || !batch->batch) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "batch must not be null");
    }
    if (capacity > 0u && out_digests == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "out_digests must not be null when capacity > 0");
    }
    auto res = batch->batch->computeDigests(
        capacity > 0u ? std::span<std::uint64_t>(out_digests, capacity) : std::span<std::uint64_t>{});
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    if (out_count != nullptr) *out_count = res.value();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_batch_compute_digests");
  }
}

int32_t atlantis_physics_batch_restore_snapshots(AtlantisPhysicsBatch* batch,
                                                 const uint8_t* const* snapshots,
                                                 const uint32_t* snapshot_sizes,
                                                 uint32_t count,
                                                 uint32_t* out_restored_count) {
  atlantis::capi::detail::clearLastError();
  if (out_restored_count != nullptr) *out_restored_count = 0u;
  try {
    if (batch == nullptr || !batch->batch) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT, "batch must not be null");
    }
    if (count == 0u || snapshots == nullptr || snapshot_sizes == nullptr) {
      return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                              "snapshots and snapshot_sizes must be non-null and count > 0");
    }
    batch->snapshotSpanScratch.resize(count);
    for (uint32_t i = 0u; i < count; ++i) {
      if (snapshot_sizes[i] > 0u && snapshots[i] == nullptr) {
        return atlantis::capi::detail::failWith(ATLANTIS_RESULT_INVALID_ARGUMENT,
                                                "snapshot pointer must not be null when snapshot_sizes[i] > 0");
      }
      batch->snapshotSpanScratch[i] =
          (snapshot_sizes[i] > 0u) ? std::span<const std::uint8_t>(snapshots[i], snapshot_sizes[i])
                                   : std::span<const std::uint8_t>{};
    }
    auto res = batch->batch->restoreSnapshots(batch->snapshotSpanScratch);
    if (res.isErr()) {
      return atlantis::capi::detail::failWith(mapErrorCode(res.error().code), res.error().message);
    }
    if (out_restored_count != nullptr) *out_restored_count = res.value();
    return ATLANTIS_RESULT_OK;
  } catch (const std::exception& ex) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR, ex.what());
  } catch (...) {
    return atlantis::capi::detail::failWith(ATLANTIS_RESULT_RUNTIME_ERROR,
                                            "unknown C++ exception in atlantis_physics_batch_restore_snapshots");
  }
}

}  // extern "C"
