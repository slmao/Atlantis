#pragma once

#include <array>
#include <cstdint>
#include <span>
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

// World- and generation-validated opaque handle to a cooked/restored complex shape owned by a PhysicsWorld (Spec 0350 R1).
struct ShapeHandle {
  std::uint32_t worldId = 0u;
  std::uint32_t slot = 0u;
  std::uint32_t generation = 0u;

  [[nodiscard]] bool isValid() const noexcept { return worldId != 0u && generation != 0u; }

  bool operator==(const ShapeHandle&) const = default;
};

// World- and generation-validated opaque handle to a CharacterVirtual instance owned by a PhysicsWorld (Spec 0354 R1).
struct CharacterHandle {
  std::uint32_t worldId = 0u;
  std::uint32_t slot = 0u;
  std::uint32_t generation = 0u;

  [[nodiscard]] bool isValid() const noexcept { return worldId != 0u && generation != 0u; }

  bool operator==(const CharacterHandle&) const = default;
};

enum class CharacterGroundState : std::uint32_t {
  OnGround = 0u,
  OnSteepGround = 1u,
  NotSupported = 2u,
  InAir = 3u,
};

enum class CharacterCreateFlags : std::uint32_t {
  None = 0u,
  EnableInnerBody = 1u << 0,
  EnhancedInternalEdgeRemoval = 1u << 1,
  InheritGroundVelocity = 1u << 2,
  PushDynamicBodies = 1u << 3,
  SyncTransformToWorld = 1u << 4,
  Default = (1u << 0) | (1u << 2) | (1u << 3) | (1u << 4),
};

[[nodiscard]] constexpr std::uint32_t toMask(CharacterCreateFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

enum class CharacterControlFlags : std::uint32_t {
  None = 0u,
  JumpPressed = 1u << 0,
  JumpHeld = 1u << 1,
  UseRootMotion = 1u << 2,
  RootMotionIncludeY = 1u << 3,
  ApplyRotation = 1u << 4,
  DisableStepUp = 1u << 5,
  DisableStickToFloor = 1u << 6,
  OverrideVerticalVelocity = 1u << 7,
};

[[nodiscard]] constexpr std::uint32_t toMask(CharacterControlFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

enum class CharacterTeleportFlags : std::uint32_t {
  None = 0u,
  ClearVelocity = 1u << 0,
  ApplyRotation = 1u << 1,
  ResetTimers = 1u << 2,
  Default = (1u << 0) | (1u << 2),
};

[[nodiscard]] constexpr std::uint32_t toMask(CharacterTeleportFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

enum class CharacterStateFlags : std::uint32_t {
  None = 0u,
  SteppedUp = 1u << 0,
  StuckToFloor = 1u << 1,
  HitWall = 1u << 2,
  HitCeiling = 1u << 3,
  Jumped = 1u << 4,
  Teleported = 1u << 5,
  MaxHitsExceeded = 1u << 6,
};

[[nodiscard]] constexpr std::uint32_t toMask(CharacterStateFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

// Descriptor for creating a feet-anchored CharacterVirtual capsule (Spec 0354 R1 / ADR 0388 D1).
struct CharacterCreateDesc {
  EntityRef entity{};
  // World-space feet position (capsule bottom sits at y=0 in local space).
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  // Unit quaternion in (x, y, z, w) order.
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  float radius = 0.35f;
  float height = 1.80f;
  float mass = 70.0f;
  float maxStrength = 150.0f;
  float maxSlopeRadians = 0.78539816f;  // 45 degrees
  float maxStepHeight = 0.40f;
  float stickToFloorStepDown = 0.50f;
  float characterPadding = 0.02f;
  float predictiveContactDistance = 0.10f;
  float penetrationRecoverySpeed = 1.0f;
  std::uint32_t layerBits = 2u;  // PhysicsLayers.Player
  std::uint32_t collisionMask = 0xFFFFFFFFu;
  std::uint32_t tagId = 0u;
  std::uint32_t colliderId = 0u;
  std::uint32_t flags = toMask(CharacterCreateFlags::Default);
};

// Per-tick gameplay movement and Root Motion control input for a CharacterVirtual (Spec 0354 R1/R3).
struct CharacterControlInput {
  CharacterHandle character{};
  // Desired world-space linear velocity (XZ horizontal; Y used only when OverrideVerticalVelocity is set).
  std::array<float, 3> desiredVelocity{0.0f, 0.0f, 0.0f};
  // Optional world-space desired displacement for this fixed tick when UseRootMotion is set.
  std::array<float, 3> rootMotionDelta{0.0f, 0.0f, 0.0f};
  // Target world rotation in (x, y, z, w) order when ApplyRotation is set.
  std::array<float, 4> facingRotation{0.0f, 0.0f, 0.0f, 1.0f};
  float gravityFactor = 1.0f;
  float airControl = 0.35f;
  float jumpSpeed = 8.0f;
  float coyoteTime = 0.12f;
  float jumpBufferTime = 0.12f;
  std::uint32_t flags = 0u;
};

// Immediate teleport / respawn request for a CharacterVirtual (runs RefreshContacts; Spec 0354 R1).
struct CharacterTeleportDesc {
  CharacterHandle character{};
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> linearVelocity{0.0f, 0.0f, 0.0f};
  std::uint32_t flags = toMask(CharacterTeleportFlags::Default);
};

// Authoritative post-step state snapshot for a CharacterVirtual (Spec 0354 R1/R3).
struct CharacterState {
  CharacterHandle character{};
  EntityRef entity{};
  BodyHandle innerBody{};
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> linearVelocity{0.0f, 0.0f, 0.0f};
  // Actual collision-resolved world displacement during the latest step (fed back to locomotion animations).
  std::array<float, 3> actualDisplacement{0.0f, 0.0f, 0.0f};
  std::array<float, 3> groundPosition{0.0f, 0.0f, 0.0f};
  std::array<float, 3> groundNormal{0.0f, 1.0f, 0.0f};
  std::array<float, 3> groundVelocity{0.0f, 0.0f, 0.0f};
  BodyHandle groundBody{};
  EntityRef groundEntity{};
  CharacterGroundState groundState = CharacterGroundState::InAir;
  std::uint32_t flags = 0u;
};

enum class MotionType : std::uint8_t {
  Static = 0u,
  Dynamic = 1u,
  Kinematic = 2u,
};

enum class ShapeKind : std::uint8_t {
  Box = 1u,
  Sphere = 2u,
  Capsule = 3u,
  // P2 complex collision shapes (Spec 0350 R1 / ADR 0384 D2).
  ConvexHull = 4u,
  TriangleMesh = 5u,
  HeightField = 6u,
  Compound = 7u,
};

enum class MotionQuality : std::uint8_t {
  Discrete = 0u,
  LinearCast = 1u,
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
  // P1 additive commands (Spec 0348 R1 / ADR 0382 D2).
  CreateBody = 6u,
  AddForce = 7u,
  SetVelocity = 8u,
  MoveKinematic = 9u,
};

// P0 command descriptor preserved verbatim for v1.34 compatibility.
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

// P1 unified command descriptor (Spec 0348 R1-R2 / ADR 0382 D1-D2).
struct PhysicsCommandV2 {
  PhysicsCommandKind kind = PhysicsCommandKind::CreateBody;
  BodyHandle handle{};
  EntityRef entity{};
  MotionType motionType = MotionType::Static;
  ShapeKind shapeKind = ShapeKind::Box;
  MotionQuality motionQuality = MotionQuality::Discrete;
  bool allowSleep = true;
  bool enabled = true;
  bool clearVelocity = false;
  bool isTrigger = false;
  bool setLinearVelocity = false;
  bool setAngularVelocity = false;
  std::uint32_t layerBits = 1u;
  std::uint32_t collisionMask = 0xFFFFFFFFu;
  std::uint32_t tagId = 0u;
  std::uint32_t colliderId = 0u;
  float mass = 1.0f;
  float gravityFactor = 1.0f;
  float friction = 0.5f;
  float restitution = 0.0f;
  float linearDamping = 0.05f;
  float angularDamping = 0.05f;
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  // Unit quaternion in (x, y, z, w) order.
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  // Box: halfExtents; Sphere: {radius, 0, 0}; Capsule: {radius, halfHeight, 0}.
  std::array<float, 3> shapeParams{0.5f, 0.5f, 0.5f};
  std::array<float, 3> scale{1.0f, 1.0f, 1.0f};
  std::array<float, 3> linearVelocity{0.0f, 0.0f, 0.0f};
  std::array<float, 3> angularVelocity{0.0f, 0.0f, 0.0f};
  // Impulse (AddImpulse) or single-step Force (AddForce).
  std::array<float, 3> vectorParam{0.0f, 0.0f, 0.0f};
};

// P2 unified command descriptor adding LocalCenter (origin vs COM), valid shape scaling, and cooked ShapeHandle (Spec 0350 R1/R4).
struct PhysicsCommandV3 {
  PhysicsCommandKind kind = PhysicsCommandKind::CreateBody;
  BodyHandle handle{};
  EntityRef entity{};
  ShapeHandle shapeHandle{};
  MotionType motionType = MotionType::Static;
  ShapeKind shapeKind = ShapeKind::Box;
  MotionQuality motionQuality = MotionQuality::Discrete;
  bool allowSleep = true;
  bool enabled = true;
  bool clearVelocity = false;
  bool isTrigger = false;
  bool setLinearVelocity = false;
  bool setAngularVelocity = false;
  std::uint32_t layerBits = 1u;
  std::uint32_t collisionMask = 0xFFFFFFFFu;
  std::uint32_t tagId = 0u;
  std::uint32_t colliderId = 0u;
  float mass = 1.0f;
  float gravityFactor = 1.0f;
  float friction = 0.5f;
  float restitution = 0.0f;
  float linearDamping = 0.05f;
  float angularDamping = 0.05f;
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  // Unit quaternion in (x, y, z, w) order.
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  // Collider center offset relative to Entity Origin (shifts Jolt COM without shifting Body::GetPosition).
  std::array<float, 3> localCenter{0.0f, 0.0f, 0.0f};
  // Box: halfExtents; Sphere: {radius, 0, 0}; Capsule: {radius, halfHeight, 0}; complex shapes use shapeHandle.
  std::array<float, 3> shapeParams{0.5f, 0.5f, 0.5f};
  // Positive shape scale (uniform required for Sphere/Capsule; positive non-uniform allowed for Box/ConvexHull/TriangleMesh/HeightField).
  std::array<float, 3> scale{1.0f, 1.0f, 1.0f};
  std::array<float, 3> linearVelocity{0.0f, 0.0f, 0.0f};
  std::array<float, 3> angularVelocity{0.0f, 0.0f, 0.0f};
  std::array<float, 3> vectorParam{0.0f, 0.0f, 0.0f};
};

// Child sub-shape entry for StaticCompound cooking (Spec 0350 R1).
struct SubShapeCookDesc {
  ShapeKind kind = ShapeKind::Box;
  std::uint32_t subColliderId = 0u;
  std::array<float, 3> localPosition{0.0f, 0.0f, 0.0f};
  std::array<float, 4> localRotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> localScale{1.0f, 1.0f, 1.0f};
  std::array<float, 3> shapeParams{0.5f, 0.5f, 0.5f};
  // Optional cooked .aphysshape blob when kind is ConvexHull / TriangleMesh / HeightField / Compound.
  std::span<const std::uint8_t> cookedBlob{};
};

// Plain CPU geometry & configuration descriptor for deterministic offline/runtime shape cooking (Spec 0350 R1 / ADR 0384 D2).
struct ShapeCookDesc {
  ShapeKind kind = ShapeKind::ConvexHull;
  std::span<const float> verticesXyz{};
  std::span<const std::uint32_t> indices{};
  std::span<const float> heightSamples{};
  std::array<float, 3> heightOffset{0.0f, 0.0f, 0.0f};
  std::array<float, 3> heightScale{1.0f, 1.0f, 1.0f};
  std::uint32_t heightSampleCount = 0u;
  std::uint32_t heightBlockSize = 2u;
  float convexHullMaxError = 0.05f;
  float simplifyTargetRatio = 1.0f;
  std::span<const SubShapeCookDesc> compoundChildren{};
  std::array<std::uint8_t, 32> sourceContentSha256{};
  std::array<std::uint8_t, 32> configSha256{};
};

// Validated header metadata of a derived .aphysshape binary blob (Spec 0350 R1).
struct ShapeBlobInfo {
  std::uint32_t schemaVersion = 0u;
  std::uint64_t joltFingerprint = 0u;
  ShapeKind shapeKind = ShapeKind::Box;
  std::uint32_t payloadBytes = 0u;
  bool isDynamicCompatible = false;
  std::array<std::uint8_t, 32> sourceContentSha256{};
  std::array<std::uint8_t, 32> configSha256{};
};

enum class DebugDrawFlags : std::uint32_t {
  None = 0u,
  SolidBodies = 1u << 0,
  Triggers = 1u << 1,
  Sleeping = 1u << 2,
  CenterOfMass = 1u << 3,
  Default = (1u << 0) | (1u << 1) | (1u << 2),
};

[[nodiscard]] constexpr std::uint32_t toMask(DebugDrawFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

struct DebugDrawOptions {
  std::uint32_t flags = toMask(DebugDrawFlags::Default);
  std::uint32_t maxSegments = 65536u;
};

struct DebugLineSegment {
  std::array<float, 3> a{0.0f, 0.0f, 0.0f};
  std::array<float, 3> b{0.0f, 0.0f, 0.0f};
  std::array<float, 4> color{0.2f, 0.95f, 0.4f, 1.0f};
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

enum class PhysicsQueryKind : std::uint32_t {
  Raycast = 1u,
  OverlapSphere = 2u,
  OverlapBox = 3u,
  OverlapCapsule = 4u,
  ShapeCastSphere = 5u,
  ShapeCastBox = 6u,
  ShapeCastCapsule = 7u,
};

enum class PhysicsQueryFlags : std::uint32_t {
  None = 0u,
  IncludeTriggers = 1u << 0,
  ClosestOnly = 1u << 1,
  IgnoreBackfaces = 1u << 2,
};

[[nodiscard]] constexpr std::uint32_t toMask(PhysicsQueryFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

struct PhysicsQuery {
  PhysicsQueryKind kind = PhysicsQueryKind::Raycast;
  std::uint32_t layerMask = 0xFFFFFFFFu;
  std::uint32_t flags = toMask(PhysicsQueryFlags::IgnoreBackfaces);
  std::uint32_t maxHits = 0u;  // 0 = unbounded (unless ClosestOnly is set)
  float maxDistance = 100.0f;
  BodyHandle ignoreBody{};
  EntityRef ignoreEntity{};
  std::array<float, 3> origin{0.0f, 0.0f, 0.0f};
  std::array<float, 3> direction{0.0f, 0.0f, -1.0f};
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> shapeParams{0.5f, 0.5f, 0.5f};
};

struct PhysicsQueryHit {
  std::uint32_t queryIndex = 0u;
  std::uint32_t flags = 0u;  // bit 0 = isTrigger
  BodyHandle body{};
  EntityRef entity{};
  std::uint32_t colliderId = 0u;
  std::uint32_t tagId = 0u;
  std::uint32_t subShapeId = 0u;
  float distance = 0.0f;
  std::array<float, 3> point{0.0f, 0.0f, 0.0f};
  std::array<float, 3> normal{0.0f, 0.0f, 0.0f};
};

struct PhysicsQueryRange {
  std::uint32_t offset = 0u;
  std::uint32_t count = 0u;
};

enum class PhysicsEventKind : std::uint32_t {
  ContactEnter = 1u,
  ContactStay = 2u,
  ContactExit = 3u,
  TriggerEnter = 4u,
  TriggerStay = 5u,
  TriggerExit = 6u,
};

struct PhysicsEvent {
  PhysicsEventKind kind = PhysicsEventKind::ContactEnter;
  std::uint32_t flags = 0u;
  BodyHandle bodyA{};
  BodyHandle bodyB{};
  EntityRef entityA{};
  EntityRef entityB{};
  std::uint32_t tagIdA = 0u;
  std::uint32_t tagIdB = 0u;
  std::uint32_t colliderIdA = 0u;
  std::uint32_t colliderIdB = 0u;
  std::array<float, 3> contactPoint{0.0f, 0.0f, 0.0f};
  std::array<float, 3> contactNormal{0.0f, 0.0f, 0.0f};
  float penetrationDepth = 0.0f;
  float normalImpulse = 0.0f;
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
