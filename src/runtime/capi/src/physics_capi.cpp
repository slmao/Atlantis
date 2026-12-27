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
  std::vector<atlantis::physics::BodyHandle> handleScratch;
  mutable std::vector<atlantis::physics::BodyState> stateScratch;
};

namespace {

static_assert(sizeof(AtlantisPhysicsBodyHandle) == 16u);
static_assert(sizeof(AtlantisPhysicsWorldConfigV1) == 32u);
static_assert(sizeof(AtlantisPhysicsCommandV1) == 168u);
static_assert(sizeof(AtlantisPhysicsBodyStateV1) == 104u);
static_assert(sizeof(AtlantisPhysicsWorldStatsV1) == 32u);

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

}  // extern "C"
