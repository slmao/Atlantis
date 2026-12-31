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

// World- and generation-validated opaque handle to a TwoBodyConstraint owned by a PhysicsWorld (Spec 0356 R1).
struct JointHandle {
  std::uint32_t worldId = 0u;
  std::uint32_t slot = 0u;
  std::uint32_t generation = 0u;

  [[nodiscard]] bool isValid() const noexcept { return worldId != 0u && generation != 0u; }

  bool operator==(const JointHandle&) const = default;
};

// World- and generation-validated opaque handle to an articulated JPH::Ragdoll owned by a PhysicsWorld (Spec 0359 R1).
struct RagdollHandle {
  std::uint32_t worldId = 0u;
  std::uint32_t slot = 0u;
  std::uint32_t generation = 0u;

  [[nodiscard]] bool isValid() const noexcept { return worldId != 0u && generation != 0u; }

  bool operator==(const RagdollHandle&) const = default;
};

// World- and generation-validated opaque handle to a JPH::VehicleConstraint owned by a PhysicsWorld (Spec 0359 R2).
struct VehicleHandle {
  std::uint32_t worldId = 0u;
  std::uint32_t slot = 0u;
  std::uint32_t generation = 0u;

  [[nodiscard]] bool isValid() const noexcept { return worldId != 0u && generation != 0u; }

  bool operator==(const VehicleHandle&) const = default;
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

// Maximum intra-world JobSystemThreadPool workers and sentinel for hardware auto-detection (Spec 0361 R1).
inline constexpr std::uint32_t kMaxPhysicsWorkerThreads = 16u;
inline constexpr std::uint32_t kAutoPhysicsWorkerThreads = 0xFFFFFFFFu;
inline constexpr std::uint32_t kMaxPhysicsBatchWorlds = 256u;
inline constexpr std::uint32_t kMaxPhysicsBatchWorkers = 16u;
inline constexpr std::uint32_t kSnapshotFormatVersion = 2u;

struct PhysicsWorldConfig {
  std::array<float, 3> gravity{0.0f, -9.81f, 0.0f};
  std::uint32_t maxBodies = 4096u;
  std::uint32_t maxBodyPairs = 16384u;
  std::uint32_t maxContactConstraints = 16384u;
  std::uint32_t tempAllocatorBytes = 10u * 1024u * 1024u;
  // 0 = JobSystemSingleThreaded (default), 1..16 = JobSystemThreadPool, kAutoPhysicsWorkerThreads = auto.
  std::uint32_t workerThreadCount = 0u;
};

// Deterministic build and runtime provenance descriptor (Spec 0361 R3 / ADR 0395 D3).
struct PhysicsDeterminismInfo {
  std::uint32_t joltVersionMajor = 5u;
  std::uint32_t joltVersionMinor = 7u;
  std::uint32_t joltVersionPatch = 0u;
  std::uint32_t workerThreadCount = 0u;
  bool crossPlatformDeterministic = false;
  bool doublePrecision = false;
  std::string joltCommitSha;
  std::string compilerId;
  std::string targetArch;
  std::string buildConfig;
};

// Metadata parsed from an APSN v1 physics snapshot header without mutating any world (Spec 0361 R2).
struct SnapshotInfo {
  std::uint32_t formatVersion = 0u;
  std::uint32_t headerSize = 0u;
  std::uint32_t flags = 0u;
  bool hasStepped = false;
  std::uint64_t topologyHash = 0u;
  std::uint64_t stepCount = 0u;
  std::uint64_t lastTickIndex = 0u;
  std::uint64_t stateDigest = 0u;
  std::uint32_t joltPayloadBytes = 0u;
  std::uint32_t characterPayloadBytes = 0u;
  std::uint32_t atlantisPayloadBytes = 0u;
  std::uint64_t payloadChecksum = 0u;
};

// Configuration for an inter-world parallel PhysicsWorldBatch arena (Spec 0361 R4 / ADR 0395 D4).
struct PhysicsBatchConfig {
  std::uint32_t worldCount = 1u;
  // 0 = sequential on caller thread (reference), 1..16 = persistent C++20 worker pool, kAutoPhysicsWorkerThreads = auto.
  std::uint32_t batchWorkerThreads = 0u;
  // Per-world config template; workerThreadCount is forced to 0 inside batch worlds to prevent nested oversubscription.
  PhysicsWorldConfig worldConfig{};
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
  Joints = 1u << 4,
  Vehicles = 1u << 5,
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

// P4-A two-body joint & constraint types (Spec 0356 R1 / ADR 0390 D1-D2).
enum class JointKind : std::uint32_t {
  Fixed = 1u,
  Hinge = 2u,
  Distance = 3u,
  SixDOF = 4u,
};

enum class JointSpace : std::uint32_t {
  LocalToEntity = 0u,
  WorldSpace = 1u,
};

enum class JointSpringMode : std::uint32_t {
  FrequencyAndDamping = 0u,
  StiffnessAndDamping = 1u,
  MassNormalizedStiffnessAndDamping = 2u,
};

enum class JointMotorState : std::uint8_t {
  Off = 0u,
  Velocity = 1u,
  Position = 2u,
  PositionAndVelocity = 3u,
};

enum class JointCreateFlags : std::uint32_t {
  None = 0u,
  Enabled = 1u << 0,
  DisableConnectedCollision = 1u << 1,
  AutoDetectAnchor = 1u << 2,
  SwingPyramid = 1u << 3,
  Default = Enabled | DisableConnectedCollision,
};

[[nodiscard]] constexpr std::uint32_t toMask(JointCreateFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

enum class JointControlFlags : std::uint32_t {
  None = 0u,
  SetEnabled = 1u << 0,
  EnabledValue = 1u << 1,
  SetMotor = 1u << 2,
  SetLimits = 1u << 3,
  SetSpring = 1u << 4,
  SetFriction = 1u << 5,
  WakeBodies = 1u << 6,
};

[[nodiscard]] constexpr std::uint32_t toMask(JointControlFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

enum class JointStateFlags : std::uint32_t {
  None = 0u,
  Enabled = 1u << 0,
  Broken = 1u << 1,
  JustBroke = 1u << 2,
  MotorActive = 1u << 3,
  AtMinLimit = 1u << 4,
  AtMaxLimit = 1u << 5,
};

[[nodiscard]] constexpr std::uint32_t toMask(JointStateFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

struct JointCreateDesc {
  JointKind kind = JointKind::Fixed;
  JointSpace space = JointSpace::LocalToEntity;
  std::uint32_t flags = toMask(JointCreateFlags::Default);
  // Zero handle attaches bodyB to JPH::Body::sFixedToWorld (ADR 0390 D1).
  BodyHandle bodyA{};
  BodyHandle bodyB{};
  std::array<float, 3> anchorA{0.0f, 0.0f, 0.0f};
  std::array<float, 3> anchorB{0.0f, 0.0f, 0.0f};
  // Primary axis (Hinge axis or SixDOF/Fixed AxisX) and optional perpendicular normal (AxisY for SixDOF/Fixed).
  std::array<float, 3> axisA{0.0f, 1.0f, 0.0f};
  std::array<float, 3> normalA{0.0f, 0.0f, 0.0f};
  std::array<float, 3> axisB{0.0f, 1.0f, 0.0f};
  std::array<float, 3> normalB{0.0f, 0.0f, 0.0f};
  // Hinge uses [0] (rad); Distance uses [0] (m, <0 auto-detects); SixDOF uses [0..5] (TX,TY,TZ,RX,RY,RZ).
  std::array<float, 6> limitsMin{-3.14159265f, -3.14159265f, -3.14159265f, -3.14159265f, -3.14159265f, -3.14159265f};
  std::array<float, 6> limitsMax{3.14159265f, 3.14159265f, 3.14159265f, 3.14159265f, 3.14159265f, 3.14159265f};
  JointSpringMode springMode = JointSpringMode::FrequencyAndDamping;
  std::array<float, 3> springFrequency{0.0f, 0.0f, 0.0f};
  std::array<float, 3> springDamping{0.0f, 0.0f, 0.0f};
  std::array<float, 6> maxFriction{0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f};
  float motorFrequency = 2.0f;
  float motorDamping = 1.0f;
  float motorMaxForce = 0.0f;   // 0 = unbounded
  float motorMaxTorque = 0.0f;  // 0 = unbounded
  float breakForce = 0.0f;      // 0 = unbreakable
  float breakTorque = 0.0f;     // 0 = unbreakable
  std::uint32_t tagId = 0u;
  std::uint8_t velocityStepsOverride = 0u;
  std::uint8_t positionStepsOverride = 0u;
};

struct JointControlInput {
  JointHandle joint{};
  std::uint32_t flags = toMask(JointControlFlags::WakeBodies);
  // Hinge uses [0]; SixDOF uses [0..5] (TX,TY,TZ,RX,RY,RZ).
  std::array<JointMotorState, 6> motorStates{JointMotorState::Off, JointMotorState::Off, JointMotorState::Off,
                                             JointMotorState::Off, JointMotorState::Off, JointMotorState::Off};
  JointSpringMode springMode = JointSpringMode::FrequencyAndDamping;
  std::array<float, 3> targetLinearVelocity{0.0f, 0.0f, 0.0f};
  // Hinge target angle (rad) or target angular velocity (rad/s when Velocity-only).
  float targetAngularScalar = 0.0f;
  std::array<float, 3> targetPosition{0.0f, 0.0f, 0.0f};
  float maxFrictionScalar = 0.0f;
  // SixDOF target angular velocity (Body2 CS); also used as Hinge target angular velocity when PositionAndVelocity.
  std::array<float, 3> targetAngularVelocity{0.0f, 0.0f, 0.0f};
  float springFrequency = 0.0f;
  // SixDOF target orientation unit quaternion (x, y, z, w) in Body1 CS.
  std::array<float, 4> targetOrientation{0.0f, 0.0f, 0.0f, 1.0f};
  float limitMin = 0.0f;
  float limitMax = 0.0f;
  float springDamping = 0.0f;
  float motorMaxTorqueOrForce = 0.0f;  // >0 overrides symmetric motor force/torque limit
};

struct JointState {
  JointHandle joint{};
  JointKind kind = JointKind::Fixed;
  std::uint32_t flags = 0u;
  std::uint32_t tagId = 0u;
  BodyHandle bodyA{};
  BodyHandle bodyB{};
  EntityRef entityA{};
  EntityRef entityB{};
  float currentAngle = 0.0f;
  float currentDistance = 0.0f;
  float appliedForce = 0.0f;
  float appliedTorque = 0.0f;
};

// P4-B Ragdoll types (Spec 0359 R1 / ADR 0393 D1).
inline constexpr std::uint32_t kMaxRagdollParts = 64u;
inline constexpr std::uint32_t kMaxVehicleWheels = 16u;
inline constexpr std::uint32_t kMaxVehicleDifferentials = 4u;
inline constexpr std::uint32_t kMaxVehicleAntiRollBars = 4u;

enum class RagdollJointKind : std::uint32_t {
  None = 0u,
  Fixed = 1u,
  Hinge = 2u,
  SwingTwist = 3u,
};

enum class RagdollMode : std::uint32_t {
  Disabled = 0u,
  Kinematic = 1u,
  Powered = 2u,
  Dynamic = 3u,
};

enum class RagdollCreateFlags : std::uint32_t {
  None = 0u,
  Stabilize = 1u << 0,
  DisableParentChildCollision = 1u << 1,
  DisableAllSelfCollision = 1u << 2,
  StartActive = 1u << 3,
  Default = Stabilize | DisableParentChildCollision | StartActive,
};

[[nodiscard]] constexpr std::uint32_t toMask(RagdollCreateFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

enum class RagdollControlFlags : std::uint32_t {
  None = 0u,
  SetMode = 1u << 0,
  SetPose = 1u << 1,
  ResetWarmStart = 1u << 2,
  DriveKinematics = 1u << 3,
  DriveMotors = 1u << 4,
  WakeBodies = 1u << 5,
};

[[nodiscard]] constexpr std::uint32_t toMask(RagdollControlFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

struct RagdollPartDesc {
  std::int32_t parentIndex = -1;
  ShapeKind shapeKind = ShapeKind::Capsule;
  RagdollJointKind jointKind = RagdollJointKind::SwingTwist;
  EntityRef entity{};
  std::uint32_t layerBits = 2u;
  std::uint32_t collisionMask = 0xFFFFFFFFu;
  std::uint32_t tagId = 0u;
  std::uint32_t colliderId = 0u;
  // Box: halfExtents; Sphere: {radius, 0, 0}; Capsule: {radius, halfHeight, 0}.
  std::array<float, 3> shapeParams{0.12f, 0.20f, 0.12f};
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  // World-space bind-pose parent joint pivot, primary twist/hinge axis & perpendicular plane axis.
  std::array<float, 3> jointPosition{0.0f, 0.0f, 0.0f};
  std::array<float, 3> jointTwistAxis{0.0f, 1.0f, 0.0f};
  std::array<float, 3> jointPlaneAxis{1.0f, 0.0f, 0.0f};
  float mass = 5.0f;
  float friction = 0.5f;
  float restitution = 0.05f;
  float linearDamping = 0.08f;
  float angularDamping = 0.12f;
  // SwingTwist: twistMin <= 0 <= twistMax, normalHalfCone >= 0, planeHalfCone >= 0; Hinge: twistMin <= 0 <= twistMax.
  float twistMinRadians = -0.5235988f;
  float twistMaxRadians = 0.5235988f;
  float normalHalfConeRadians = 0.7853982f;
  float planeHalfConeRadians = 0.7853982f;
  float motorFrequency = 8.0f;
  float motorDamping = 1.0f;
  float motorMaxTorque = 150.0f;
};

struct RagdollCreateDesc {
  RagdollMode initialMode = RagdollMode::Dynamic;
  std::uint32_t flags = toMask(RagdollCreateFlags::Default);
  std::uint32_t tagId = 0u;
  std::span<const RagdollPartDesc> parts{};
};

struct RagdollPartPose {
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
};

struct RagdollControlInput {
  RagdollHandle ragdoll{};
  RagdollMode mode = RagdollMode::Dynamic;
  std::uint32_t flags = 0u;
  float driveDeltaTime = 1.0f / 60.0f;
  std::span<const RagdollPartPose> targetPoses{};
};

struct RagdollPartState {
  RagdollHandle ragdoll{};
  std::uint32_t partIndex = 0u;
  std::uint32_t flags = 0u;  // bit 0 = active, bit 1 = inBroadPhase
  EntityRef entity{};
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  std::array<float, 4> rotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> linearVelocity{0.0f, 0.0f, 0.0f};
  std::array<float, 3> angularVelocity{0.0f, 0.0f, 0.0f};
};

// P4-B Wheeled Vehicle types (Spec 0359 R2 / ADR 0393 D2).
enum class VehicleCollisionTesterKind : std::uint32_t {
  Ray = 0u,
  CastSphere = 1u,
  CastCylinder = 2u,
};

enum class VehicleTransmissionMode : std::uint32_t {
  Auto = 0u,
  Manual = 1u,
};

enum class VehicleCreateFlags : std::uint32_t {
  None = 0u,
  Enabled = 1u << 0,
  EnableSuspensionForcePoint = 1u << 1,
  Default = Enabled,
};

[[nodiscard]] constexpr std::uint32_t toMask(VehicleCreateFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

enum class VehicleControlFlags : std::uint32_t {
  None = 0u,
  SetDriverInput = 1u << 0,
  SetManualGear = 1u << 1,
  WakeBody = 1u << 2,
};

[[nodiscard]] constexpr std::uint32_t toMask(VehicleControlFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

enum class VehicleStateFlags : std::uint32_t {
  None = 0u,
  Active = 1u << 0,
  AnyWheelGrounded = 1u << 1,
  AllWheelsGrounded = 1u << 2,
};

[[nodiscard]] constexpr std::uint32_t toMask(VehicleStateFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

enum class VehicleWheelStateFlags : std::uint32_t {
  None = 0u,
  HasContact = 1u << 0,
  HitHardPoint = 1u << 1,
};

[[nodiscard]] constexpr std::uint32_t toMask(VehicleWheelStateFlags f) noexcept {
  return static_cast<std::uint32_t>(f);
}

struct VehicleWheelDesc {
  EntityRef visualEntity{};
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  std::array<float, 3> suspensionForcePoint{0.0f, 0.0f, 0.0f};
  std::array<float, 3> suspensionDirection{0.0f, -1.0f, 0.0f};
  std::array<float, 3> steeringAxis{0.0f, 1.0f, 0.0f};
  std::array<float, 3> wheelUp{0.0f, 1.0f, 0.0f};
  std::array<float, 3> wheelForward{0.0f, 0.0f, 1.0f};
  float suspensionMinLength = 0.25f;
  float suspensionMaxLength = 0.50f;
  float suspensionPreloadLength = 0.0f;
  float suspensionFrequency = 2.0f;
  float suspensionDamping = 0.5f;
  float radius = 0.35f;
  float width = 0.24f;
  float inertia = 0.9f;
  float angularDamping = 0.2f;
  float maxSteerAngleRadians = 0.5235988f;
  float maxBrakeTorque = 1500.0f;
  float maxHandBrakeTorque = 0.0f;
  float longitudinalFrictionScale = 1.0f;
  float lateralFrictionScale = 1.0f;
};

struct VehicleDifferentialDesc {
  std::int32_t leftWheel = -1;
  std::int32_t rightWheel = -1;
  float differentialRatio = 3.42f;
  float leftRightSplit = 0.5f;
  float limitedSlipRatio = 1.4f;
  float engineTorqueRatio = 1.0f;
};

struct VehicleAntiRollBarDesc {
  std::int32_t leftWheel = 0;
  std::int32_t rightWheel = 1;
  float stiffness = 1000.0f;
};

struct VehicleCreateDesc {
  BodyHandle chassisBody{};
  std::uint32_t flags = toMask(VehicleCreateFlags::Default);
  VehicleCollisionTesterKind collisionTesterKind = VehicleCollisionTesterKind::CastCylinder;
  std::uint32_t wheelCollisionMask = 0xFFFFFFFFu;
  std::uint32_t tagId = 0u;
  std::array<float, 3> up{0.0f, 1.0f, 0.0f};
  std::array<float, 3> forward{0.0f, 0.0f, 1.0f};
  float maxPitchRollAngleRadians = 1.0471976f;  // 60 deg
  float collisionTesterRadius = 0.35f;          // used by CastSphere
  float engineMaxTorque = 500.0f;
  float engineMinRpm = 1000.0f;
  float engineMaxRpm = 6000.0f;
  float engineInertia = 0.5f;
  float engineAngularDamping = 0.2f;
  VehicleTransmissionMode transmissionMode = VehicleTransmissionMode::Auto;
  float shiftUpRpm = 4200.0f;
  float shiftDownRpm = 2000.0f;
  float clutchStrength = 10.0f;
  float switchTime = 0.25f;
  float differentialLimitedSlipRatio = 1.4f;
  std::uint32_t differentialCount = 0u;
  std::array<VehicleDifferentialDesc, kMaxVehicleDifferentials> differentials{};
  std::uint32_t antiRollBarCount = 0u;
  std::array<VehicleAntiRollBarDesc, kMaxVehicleAntiRollBars> antiRollBars{};
  std::span<const VehicleWheelDesc> wheels{};
};

struct VehicleControlInput {
  VehicleHandle vehicle{};
  std::uint32_t flags = toMask(VehicleControlFlags::SetDriverInput) | toMask(VehicleControlFlags::WakeBody);
  float forward = 0.0f;     // [-1, 1]
  float right = 0.0f;       // [-1, 1]
  float brake = 0.0f;       // [0, 1]
  float handBrake = 0.0f;   // [0, 1]
  std::int32_t manualGear = 1;
  float clutchFriction = 1.0f;
};

struct VehicleState {
  VehicleHandle vehicle{};
  BodyHandle chassisBody{};
  EntityRef chassisEntity{};
  std::uint32_t flags = 0u;
  std::uint32_t tagId = 0u;
  std::uint32_t wheelCount = 0u;
  std::uint32_t groundedWheelCount = 0u;
  std::int32_t currentGear = 0;
  float engineRpm = 0.0f;
  float speedMetersPerSecond = 0.0f;
  float forwardSpeedMetersPerSecond = 0.0f;
};

struct VehicleWheelState {
  VehicleHandle vehicle{};
  std::uint32_t wheelIndex = 0u;
  std::uint32_t flags = 0u;
  EntityRef visualEntity{};
  EntityRef contactEntity{};
  std::array<float, 3> worldPosition{0.0f, 0.0f, 0.0f};
  std::array<float, 4> worldRotation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> contactPoint{0.0f, 0.0f, 0.0f};
  std::array<float, 3> contactNormal{0.0f, 1.0f, 0.0f};
  float suspensionLength = 0.0f;
  float steerAngleRadians = 0.0f;
  float rotationAngleRadians = 0.0f;
  float angularVelocity = 0.0f;
  float longitudinalSlip = 0.0f;
  float lateralSlip = 0.0f;
};

}  // namespace atlantis::physics
