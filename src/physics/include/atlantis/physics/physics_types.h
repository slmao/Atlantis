#pragma once

#include <array>
#include <cstdint>
#include <string>

namespace atlantis::physics {

// 16-byte RFC 9562 GUID value (decoupled from AssetSystem/World headers; ADR 0378 D2).
struct PhysicsGuid {
  std::array<std::uint8_t, 16> bytes{};

  [[nodiscard]] bool isNil() const noexcept {
    for (std::uint8_t b : bytes) {
      if (b != 0u) return false;
    }
    return true;
  }

  bool operator==(const PhysicsGuid&) const = default;
};

// Generation-stamped entity association (never truncates GUID into native BodyID; Spec 0344 R2).
struct EntityRef {
  PhysicsGuid guid{};
  std::uint64_t generation = 0u;

  bool operator==(const EntityRef&) const = default;
};

// World- and generation-validated opaque handle to a rigid body in a PhysicsWorld.
struct BodyHandle {
  std::uint32_t worldId = 0u;
  std::uint32_t slot = 0u;
  std::uint32_t generation = 0u;

  [[nodiscard]] bool isValid() const noexcept { return worldId != 0u && generation != 0u; }

  bool operator==(const BodyHandle&) const = default;
};

enum class MotionType : std::uint8_t {
  Static = 0u,
  Dynamic = 1u,
};

enum class BodyStateFlags : std::uint32_t {
  None = 0u,
  IsSleeping = 1u << 0,
  JustSlept = 1u << 1,
  Teleported = 1u << 2,
};

[[nodiscard]] constexpr std::uint32_t toMask(BodyStateFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

struct PhysicsWorldConfig {
  std::array<float, 3> gravity{0.0f, -9.81f, 0.0f};
  std::uint32_t maxBodies = 4096u;
  std::uint32_t maxBodyPairs = 16384u;
  std::uint32_t maxContactConstraints = 16384u;
  std::uint32_t tempAllocatorBytes = 10u * 1024u * 1024u;
};

enum class PhysicsCommandKind : std::uint32_t {
  CreateBoxBody = 1u,
  DestroyBody = 2u,
  SetBodyEnabled = 3u,
  AddImpulse = 4u,
  Teleport = 5u,
};

struct PhysicsCommand {
  PhysicsCommandKind kind = PhysicsCommandKind::CreateBoxBody;
  BodyHandle handle{};
  EntityRef entity{};
  MotionType motionType = MotionType::Static;
  bool allowSleep = true;
  bool enabled = true;
  bool clearVelocity = false;
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  // Unit quaternion in (x, y, z, w) order.
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> halfExtents{0.5f, 0.5f, 0.5f};
  std::array<float, 3> scale{1.0f, 1.0f, 1.0f};
  std::array<float, 3> linearVelocity{0.0f, 0.0f, 0.0f};
  std::array<float, 3> angularVelocity{0.0f, 0.0f, 0.0f};
  std::array<float, 3> impulse{0.0f, 0.0f, 0.0f};
  float mass = 1.0f;
  float friction = 0.5f;
  float restitution = 0.0f;
  float linearDamping = 0.05f;
  float angularDamping = 0.05f;
};

struct BodyState {
  BodyHandle handle{};
  EntityRef entity{};
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  // Unit quaternion in (x, y, z, w) order.
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> linearVelocity{0.0f, 0.0f, 0.0f};
  std::array<float, 3> angularVelocity{0.0f, 0.0f, 0.0f};
  std::uint32_t flags = 0u;
};

struct PhysicsWorldStats {
  std::uint32_t liveBodies = 0u;
  std::uint32_t activeDynamicBodies = 0u;
  std::uint32_t maxBodies = 0u;
  std::uint64_t stepCount = 0u;
  std::uint32_t tempAllocatorBytes = 0u;
};

enum class PhysicsErrorCode : std::uint32_t {
  InvalidArgument = 1u,
  NotFound = 2u,
  CapacityExceeded = 3u,
  BufferTooSmall = 4u,
  Refused = 5u,
  BackendUnavailable = 6u,
  SimulationError = 7u,
};

struct PhysicsError {
  PhysicsErrorCode code = PhysicsErrorCode::InvalidArgument;
  std::string message;
};

}  // namespace atlantis::physics
