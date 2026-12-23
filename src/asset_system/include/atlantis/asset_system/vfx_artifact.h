#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/result.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::asset_system {

// Binary compiled VFX program artifact (.avfx v1/v2/v3/v4/v5) codec (Spec 0287-0291 / ADR 0324-0328).
// Core-only; zero RHI, Renderer, World, Runtime, or Editor dependency.
inline constexpr std::uint32_t kVfxArtifactSchemaVersionV1 = 1U;
inline constexpr std::uint32_t kVfxArtifactSchemaVersionV2 = 2U;
inline constexpr std::uint32_t kVfxArtifactSchemaVersionV3 = 3U;
inline constexpr std::uint32_t kVfxArtifactSchemaVersionV4 = 4U;
inline constexpr std::uint32_t kVfxArtifactSchemaVersion = 5U;
inline constexpr std::uint32_t kVfxSourceSchemaVersion = 1U;
inline constexpr std::uint32_t kVfxMaxParameters = 64U;
inline constexpr std::uint32_t kVfxMaxEmitters = 32U;
inline constexpr std::uint32_t kVfxMaxEmitterCapacity = 65536U;
inline constexpr std::uint32_t kVfxMaxTickHz = 240U;
inline constexpr std::uint32_t kVfxMaxRibbonPoints = 256U;
inline constexpr std::uint32_t kVfxMaxSubEmittersPerEmitter = 4U;
inline constexpr std::uint32_t kVfxMaxSubEmitterSpawnCount = 32U;
inline constexpr std::uint32_t kVfxMaxSubEmitterDepth = 2U;
inline constexpr std::size_t kVfxCurveSampleCount = 16U;

enum class VfxArtifactError : std::uint8_t {
  TooSmall,
  BadMagic,
  UnsupportedSchema,
  MalformedData,
  InvalidParameter,
  InvalidEmitter,
  InvalidValue,
};

[[nodiscard]] std::string_view toString(VfxArtifactError error) noexcept;

enum class VfxParameterType : std::uint8_t {
  Float = 0,
  LinearRgb = 1,
};

enum class VfxSimulationSpace : std::uint8_t {
  World = 0,
  Local = 1,
};

enum class VfxEmitShape : std::uint8_t {
  Point = 0,
  Sphere = 1,
  Cone = 2,
};

enum class VfxRenderMode : std::uint8_t {
  Billboard = 0,
  StretchedBillboard = 1,
  Ribbon = 2,
  Mesh = 3,
};

enum class VfxCollisionMode : std::uint8_t {
  None = 0,
  Bounce = 1,
  Kill = 2,
};

enum class VfxMeshShape : std::uint8_t {
  None = 0,
  Cube = 1,
  Octahedron = 2,
  Shard = 3,
  Ring = 4,
};

enum class VfxSimulationTier : std::uint8_t {
  CpuDeterministic = 0,
  GpuCompute = 1,
};

enum class VfxDepthCollisionMode : std::uint8_t {
  Off = 0,
  Bounce = 1,
  Kill = 2,
};

enum class VfxBlendMode : std::uint8_t {
  PremultipliedAlpha = 0,
  Additive = 1,
};

enum class VfxProceduralShape : std::uint8_t {
  Texture = 0,
  SoftRadialGlow = 1,
  SparkStreak = 2,
  SoftSmokePuff = 3,
};

// Event trigger for a deterministic child sub-emitter spawn (Spec 0289-0290 / ADR 0326-0327).
enum class VfxSubEmitterTrigger : std::uint8_t {
  None = 0,
  OnBirth = 1,
  OnDeath = 2,
  OnCollision = 3,
};

struct VfxSubEmitterRule {
  VfxSubEmitterTrigger trigger = VfxSubEmitterTrigger::OnDeath;
  std::uint32_t targetEmitterIndex = 0U;
  std::uint32_t spawnCount = 1U;       // [1, kVfxMaxSubEmitterSpawnCount]
  float probability = 1.0f;            // [0, 1]
  float inheritVelocity = 0.0f;        // [0, 1] fraction of parent velocity added to child
  bool inheritColor = false;           // multiplies child baseColor.rgb by parent baseColor.rgb
};

struct VfxParameterDecl {
  std::string id;
  VfxParameterType type = VfxParameterType::Float;
  std::array<float, 4> defaultValue{1.0f, 0.0f, 0.0f, 1.0f};
  float minValue = 0.0f;
  float maxValue = 1.0f;
};

struct VfxEmitterProgram {
  std::string id;
  std::uint32_t stableHash = 0;

  bool enabled = true;
  VfxSimulationSpace space = VfxSimulationSpace::World;
  VfxEmitShape emitShape = VfxEmitShape::Point;
  VfxRenderMode renderMode = VfxRenderMode::Billboard;
  VfxBlendMode blendMode = VfxBlendMode::PremultipliedAlpha;
  VfxProceduralShape proceduralShape = VfxProceduralShape::SoftRadialGlow;
  std::uint8_t flipbookCols = 1;
  std::uint8_t flipbookRows = 1;

  // Spawn stage (60 Hz integer tick baseline).
  std::uint32_t startTick = 0;
  std::uint32_t burstCount = 0;
  float ratePerSecond = 0.0f;
  std::uint32_t emitDurationTicks = 0;
  std::uint32_t loopCount = 1;        // 0 = infinite, 1 = one-shot, >1 = finite loops
  std::uint32_t loopPeriodTicks = 60;
  std::uint32_t capacity = 64;

  // Initialize stage.
  std::array<float, 3> localOffset{0.0f, 0.0f, 0.0f};
  float shapeRadius = 0.0f;
  float coneAngleRadians = 0.5f;
  float speedMin = 0.0f;
  float speedMax = 0.0f;
  float tiltMinRadians = 0.0f;
  float tiltMaxRadians = 0.0f;
  std::uint32_t lifeTicksMin = 30;
  std::uint32_t lifeTicksMax = 30;
  float sizeMin = 0.25f;
  float sizeMax = 0.25f;
  float rotationMinRadians = 0.0f;
  float rotationMaxRadians = 0.0f;
  std::array<float, 4> baseColorRgba{1.0f, 1.0f, 1.0f, 1.0f};

  // Update & Output stage.
  float hdrIntensity = 1.0f;
  std::array<float, 3> gravity{0.0f, 0.0f, 0.0f};
  float drag = 0.0f;
  float angularVelocityMin = 0.0f;
  float angularVelocityMax = 0.0f;
  float stretchFactor = 0.06f;
  float stretchMinLength = 0.04f;
  float flipbookFps = 0.0f;
  float buoyancy = 0.0f;

  std::array<float, kVfxCurveSampleCount> sizeOverLifeLut{
      1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f,
      1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f,
  };
  // 16 RGBA linear multipliers (alpha in [0, 1]).
  std::array<float, kVfxCurveSampleCount * 4U> colorOverLifeLut{};

  std::uint32_t textureSlotIndex = 0;
  float intensityParamWeight = 1.0f;
  float tintParamWeight = 1.0f;

  // Spec 0288 (F2 / .avfx v2) additive fields:
  bool flipbookBlend = false;
  float softFadeMeters = 0.0f;          // 0 = hard edge in drawBlends; > 0 = depth soft particle fade (m)
  std::uint32_t ribbonMaxPoints = 32U;  // [2, kVfxMaxRibbonPoints]
  float ribbonMinSegmentDist = 0.08f;   // minimum distance between trail points (m)
  float ribbonTeleportDist = 4.0f;      // > 0 breaks strip cleanly on teleport (m)
  float ribbonUvTileLength = 1.0f;      // meters per 1.0 U along ribbon arc length
  float ribbonWidth = 0.25f;            // base ribbon width (m), scaled by sizeOverLifeLut

  // Spec 0289 (F3 / .avfx v3) additive fields:
  bool triggeredOnly = false;           // true = spawns only via parent sub-emitter triggers (no burst/rate)
  float lightingInfluence = 0.0f;       // [0, 1]: 0 = unlit (F0-F2 default), >0 = scene directional + SH lighting
  float fogInfluence = 0.0f;            // [0, 1]: 0 = fog-exempt (F0-F2 default), >0 = scene height fog blend/attenuation
  std::vector<VfxSubEmitterRule> subEmitters;

  // Spec 0290 (F4 / .avfx v4) additive fields:
  float turbulenceStrength = 0.0f;       // >= 0, m/s^2 curl-noise acceleration
  float turbulenceFrequency = 1.0f;      // > 0, spatial frequency (1/m)
  float turbulenceScrollSpeed = 0.5f;    // >= 0, temporal scroll speed (1/s)
  float vortexStrength = 0.0f;           // signed m/s^2 tangential swirl around emitter +Y axis
  float vortexPull = 0.0f;               // signed m/s^2 radial pull toward emitter +Y axis
  VfxCollisionMode collisionMode = VfxCollisionMode::None;
  float collisionPlaneY = 0.0f;          // analytic world-space horizontal plane height (m)
  float collisionBounce = 0.45f;         // [0, 1] restitution coefficient on Bounce
  float collisionFriction = 0.25f;       // [0, 1] tangential velocity damping on Bounce
  float collisionRadius = 0.05f;         // >= 0, particle collision offset radius (m)
  VfxMeshShape meshShape = VfxMeshShape::None;
  std::array<float, 3> meshScale{1.0f, 1.0f, 1.0f};  // > 0 per axis
  std::array<float, 3> spinAxis{0.0f, 1.0f, 0.0f};   // zero vector = deterministic per-particle random 3D axis

  // Spec 0291 (F5 / .avfx v5) additive fields:
  VfxSimulationTier simulationTier = VfxSimulationTier::CpuDeterministic;
  VfxDepthCollisionMode depthCollisionMode = VfxDepthCollisionMode::Off;
  float depthCollisionThickness = 0.35f;             // [0.01, 10.0] m linear depth slab thickness for screen-space hits
  AssetGuid customMeshAssetGuid{};                   // nil = procedural meshShape; non-nil = catalog StaticMesh (.mesh)
};

struct VfxProgram {
  std::string id;
  std::uint32_t tickHz = 60U;
  std::uint32_t defaultSeed = 42U;
  std::array<float, 3> boundsMin{-3.0f, -0.5f, -3.0f};
  std::array<float, 3> boundsMax{3.0f, 4.0f, 3.0f};
  std::vector<VfxParameterDecl> parameters;
  std::vector<VfxEmitterProgram> emitters;
};

// Deterministic FNV-1a 32-bit hash matching Atlantis.Vfx.Authoring byte-for-byte.
[[nodiscard]] std::uint32_t computeVfxStableHash(std::string_view text) noexcept;

// Fills a colorOverLifeLut with constant (1, 1, 1, 1).
[[nodiscard]] std::array<float, kVfxCurveSampleCount * 4U> makeIdentityVfxColorLut() noexcept;

// Validates program invariants without encoding.
[[nodiscard]] atlantis::Result<bool, VfxArtifactError> validateVfxProgram(const VfxProgram& program) noexcept;

// Encodes little-endian .avfx v5 binary artifacts (byte-identical to C# VfxBinaryCompiler).
[[nodiscard]] atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeVfxArtifact(const VfxProgram& program);

// Encodes little-endian .avfx v4 legacy artifacts (for backward-compatibility tests; rejects F5 tier/depth/customMesh).
[[nodiscard]] atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeVfxArtifactV4(
    const VfxProgram& program);

// Encodes little-endian .avfx v3 legacy artifacts (for backward-compatibility tests; rejects F4/F5 features).
[[nodiscard]] atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeVfxArtifactV3(
    const VfxProgram& program);

// Encodes little-endian .avfx v2 legacy artifacts (for backward-compatibility tests; rejects F3/F4/F5 features).
[[nodiscard]] atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeVfxArtifactV2(
    const VfxProgram& program);

// Encodes little-endian .avfx v1 legacy artifacts (for backward-compatibility tests; rejects Ribbon & F3/F4/F5).
[[nodiscard]] atlantis::Result<std::vector<std::byte>, VfxArtifactError> encodeVfxArtifactV1(
    const VfxProgram& program);

// Decodes little-endian .avfx v1, v2, v3, v4, and v5 binary artifacts cleanly.
[[nodiscard]] atlantis::Result<VfxProgram, VfxArtifactError> decodeVfxArtifact(std::span<const std::byte> bytes);

// Built-in reference Tidefront Metal Impact program (flash 1x6, sparks 48x36, smoke 24x54, seed 42).
[[nodiscard]] VfxProgram makeImpactMetalProgram(std::uint32_t smokeCount = 24U, std::uint32_t smokeLifeTicks = 54U);

// Built-in continuous looping smoke column reference program for F0/F1 steady-state & Drain tests.
[[nodiscard]] VfxProgram makeSmokeColumnProgram();

// Built-in continuous ribbon trail reference program for F2 Ribbon / Trail & teleport-break tests.
[[nodiscard]] VfxProgram makeRibbonTrailProgram();

// Built-in multi-stage firework burst reference program for F3 Sub-Emitter + Lighting + Fog tests.
[[nodiscard]] VfxProgram makeFireworkBurstProgram();

// Built-in vortex + curl-noise + instanced 3D mesh crystal/ring program for F4 force & mesh tests.
[[nodiscard]] VfxProgram makeArcaneVortexProgram();

// Built-in tumbling 3D shard debris + plane Bounce + OnCollision sub-emitter program for F4 tests.
[[nodiscard]] VfxProgram makeDebrisShatterProgram();

}  // namespace atlantis::asset_system
