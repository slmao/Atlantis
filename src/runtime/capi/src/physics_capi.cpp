#include <atlantis/runtime_capi/atlantis_runtime_capi.h>

#include "capi_error_internal.h"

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
  std::unique_ptr<atlantis::physics::PhysicsWorld> world;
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
};

namespace {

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
    holder->world = std::move(created.value());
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

}  // extern "C"
