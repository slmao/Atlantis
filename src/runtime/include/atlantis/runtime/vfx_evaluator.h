#pragma once

#include <atlantis/asset_system/vfx_artifact.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::runtime {

// Stop policy for an active VFX instance (Spec 0284 R3 / ADR 0321 D2).
enum class VfxStopMode : std::uint8_t {
  Drain = 0,  // Stop new emissions; let existing particles/ribbons live out their remaining lifetime.
  Kill = 1,   // Immediately remove all particles/ribbons and recycle the instance slot.
};

enum class VfxInstanceState : std::uint8_t {
  Playing = 0,
  Paused = 1,
  Draining = 2,
};

// Explicit world-space spawn/attachment transform for a VFX instance.
struct VfxTransform {
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  // Surface normal / emitter local +Y axis (normalized on use; defaults to world +Y).
  std::array<float, 3> normal{0.0f, 1.0f, 0.0f};
  float scale = 1.0f;
};

// Read-only particle entry produced once per fixed tick and consumed across any number of views/captures.
struct VfxSnapshotParticle {
  std::array<float, 3> center{0.0f, 0.0f, 0.0f};
  std::array<float, 3> velocity{0.0f, 0.0f, 0.0f};
  float width = 0.25f;
  float height = 0.25f;
  float rotation = 0.0f;
  std::array<float, 3> rgb{1.0f, 1.0f, 1.0f};  // linear HDR RGB * intensity
  float alpha = 1.0f;                          // straight alpha [0, 1]
  std::array<float, 4> uvRect{0.0f, 0.0f, 1.0f, 1.0f};
  std::array<float, 2> nextUvOffset{0.0f, 0.0f};
  float flipbookBlendFactor = 0.0f;
  float softFadeMeters = 0.0f;
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
  std::array<float, 4> orientation{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 3> meshScale{1.0f, 1.0f, 1.0f};
  asset_system::VfxRenderMode renderMode = asset_system::VfxRenderMode::Billboard;
  asset_system::VfxBlendMode blendMode = asset_system::VfxBlendMode::PremultipliedAlpha;
  asset_system::VfxProceduralShape proceduralShape = asset_system::VfxProceduralShape::SoftRadialGlow;
  asset_system::VfxMeshShape meshShape = asset_system::VfxMeshShape::None;
  asset_system::AssetGuid customMeshAssetGuid{};
  std::uint32_t textureSlotIndex = 0U;
  std::uint32_t instanceOrderId = 0U;
  std::uint32_t emitterIndex = 0U;
  std::uint32_t birthSeq = 0U;
};

// Read-only Ribbon / Trail point produced once per fixed tick (Spec 0285 R4 / ADR 0322 D4).
struct VfxSnapshotRibbonPoint {
  std::array<float, 3> position{0.0f, 0.0f, 0.0f};
  float width = 0.25f;
  float arcLengthU = 0.0f;
  std::array<float, 3> rgb{1.0f, 1.0f, 1.0f};
  float alpha = 1.0f;
};

// One contiguous ribbon strip (>= 2 points, broken cleanly on teleport).
struct VfxSnapshotRibbon {
  std::vector<VfxSnapshotRibbonPoint> points;
  asset_system::VfxBlendMode blendMode = asset_system::VfxBlendMode::PremultipliedAlpha;
  float softFadeMeters = 0.0f;
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
  std::uint32_t textureSlotIndex = 0U;
  std::uint32_t instanceOrderId = 0U;
  std::uint32_t emitterIndex = 0U;
  std::uint32_t segmentId = 0U;
};

// Read-only GPU Compute emitter snapshot record (Spec 0291 R4 / ADR 0328 D2).
struct VfxSnapshotGpuEmitter {
  std::uint64_t instanceHandle = 0U;
  std::uint32_t programHandle = 0U;
  std::uint32_t instanceOrderId = 0U;
  std::uint32_t emitterIndex = 0U;
  const asset_system::VfxEmitterProgram* emitter = nullptr;
  VfxTransform transform{};
  std::uint32_t seed = 42U;
  std::uint32_t tickHz = 60U;
  std::uint32_t instanceTick = 0U;
  std::uint32_t spawnBegin = 0U;
  std::uint32_t pendingSpawnCount = 0U;
  std::uint32_t pendingTicks = 0U;
  std::uint32_t estimatedLiveParticles = 0U;
  bool needsReset = true;
  std::array<float, 4> tintedBaseColorRgba{1.0f, 1.0f, 1.0f, 1.0f};
  float effectiveHdrIntensity = 1.0f;
};

// Read-only per-tick simulation snapshot shared across live viewports, secondary cameras, and captures.
struct VfxSimulationSnapshot {
  std::uint64_t totalTicksStepped = 0U;
  std::uint32_t activeInstances = 0U;
  std::uint32_t activeEmitters = 0U;
  std::uint32_t liveParticles = 0U;  // Exact CPU live particle count (matches particles.size()).
  std::uint32_t cpuLiveParticles = 0U;
  std::uint32_t gpuEstimatedLiveParticles = 0U;
  std::uint32_t liveRibbonPoints = 0U;
  std::uint32_t peakLiveParticles = 0U;
  std::uint64_t spawnRejected = 0U;
  std::uint64_t subEmitterSpawns = 0U;
  std::uint64_t collisionEvents = 0U;
  std::uint64_t cumulativeParticleTicks = 0U;
  bool hasSoftVfx = false;
  bool hasGpuComputeVfx = false;
  std::array<float, 3> worldBoundsMin{0.0f, 0.0f, 0.0f};
  std::array<float, 3> worldBoundsMax{0.0f, 0.0f, 0.0f};
  std::vector<VfxSnapshotParticle> particles;
  std::vector<VfxSnapshotRibbon> ribbons;
  std::vector<VfxSnapshotGpuEmitter> gpuEmitters;
};

// Deterministic 32-bit hash, uniform [0, 1) sampler, and divergence-free 3D curl noise matching C# byte-for-byte.
[[nodiscard]] std::uint32_t vfxHash32(std::uint32_t x) noexcept;
[[nodiscard]] float vfxRandom01(std::uint32_t instanceSeed, std::uint32_t emitterHash, std::uint32_t birthSeq,
                                std::uint32_t moduleTag, std::uint32_t channel) noexcept;
[[nodiscard]] std::array<float, 3> vfxCurlNoise3D(const std::array<float, 3>& position, float frequency,
                                                  float scrollTime) noexcept;

// Pure-CPU fixed-step 60 Hz VFX evaluator (Spec 0284 R3 / Spec 0285 R2-R4 / ADR 0321-0322).
// Zero Vulkan/RHI dependency; frame-thread-only; not thread-safe.
class VfxEvaluator {
 public:
  static constexpr std::uint32_t kMaxInstances = 512U;
  static constexpr std::uint32_t kDefaultMaxWorldParticles = 65536U;
  static constexpr std::uint32_t kBaselineTickHz = 60U;
  static constexpr std::uint32_t kMaxSubstepsPerCall = 16U;

  explicit VfxEvaluator(std::uint32_t maxWorldParticles = kDefaultMaxWorldParticles);

  void setMaxWorldParticles(std::uint32_t limit) noexcept;
  [[nodiscard]] std::uint32_t maxWorldParticles() const noexcept { return maxWorldParticles_; }

  // Spec 0291 R4: when enabled by VfxHost on compute-capable Vulkan devices, GpuCompute emitters offload
  // per-particle simulation to vfx_gpu_sim.comp.slang while VfxEvaluator tracks lifecycle & spawn ranges.
  void setOffloadGpuComputeToDevice(bool offload) noexcept { offloadGpuComputeToDevice_ = offload; }
  [[nodiscard]] bool offloadGpuComputeToDevice() const noexcept { return offloadGpuComputeToDevice_; }

  // Consumes pending GPU spawn/tick deltas after VfxHost records a GPU compute frame dispatch.
  void consumeGpuDispatchDeltas() noexcept;

  // Spec 0302 R5 / ADR 0337 D4: Permanently disables GPU offload and deterministically replays any
  // active GpuCompute emitters onto the CPU path so they remain visible immediately on fallback.
  void fallbackGpuEmittersToCpu();

  // Advances scene generation, immediately releasing all active instances and invalidating prior handles.
  void setSceneGeneration(std::uint64_t sceneGeneration) noexcept;
  [[nodiscard]] std::uint64_t sceneGeneration() const noexcept { return sceneGeneration_; }

  void clearAll() noexcept;

  [[nodiscard]] std::optional<std::uint64_t> spawnInstance(const asset_system::VfxProgram* program,
                                                           std::uint32_t programKey, const VfxTransform& transform,
                                                           bool looping, std::uint32_t seedOverride = 0U,
                                                           bool useSeedOverride = false);
  [[nodiscard]] bool isHandleAlive(std::uint64_t handle) const noexcept;
  [[nodiscard]] bool stop(std::uint64_t handle, VfxStopMode mode);
  [[nodiscard]] bool setPaused(std::uint64_t handle, bool paused) noexcept;
  [[nodiscard]] bool setTransform(std::uint64_t handle, const VfxTransform& transform) noexcept;
  [[nodiscard]] bool setFloatParam(std::uint64_t handle, std::string_view paramId, float value) noexcept;
  [[nodiscard]] bool setColorParam(std::uint64_t handle, std::string_view paramId,
                                   const std::array<float, 3>& linearRgb) noexcept;

  // Kills all instances referencing a released programKey.
  void invalidateProgram(std::uint32_t programKey) noexcept;

  // Spec 0292 R1: Hot-reloads active instances referencing programKey onto an updated program in-place
  // (preserves handles, transforms, looping flags, and seed while resetting simulation state to tick 0).
  void resetInstancesForProgram(std::uint32_t programKey, const asset_system::VfxProgram* updatedProgram) noexcept;

  // Advances the simulation by an exact integer number of discrete ticks (0 ticks only refreshes snapshot).
  void stepExactTicks(std::uint32_t tickCount);

  // Accumulates fixed-step time rationally at 60 Hz (returns discrete ticks stepped; 0 is a read-only no-op).
  [[nodiscard]] std::uint32_t stepFixedSeconds(double deltaSeconds);

  // Forces a snapshot rebuild from current state without advancing time or RNG.
  void rebuildSnapshot();

  [[nodiscard]] const VfxSimulationSnapshot& snapshot() const noexcept { return snapshot_; }
  [[nodiscard]] bool hasActiveOrLiveWork() const noexcept { return activeInstanceCount_ > 0U; }

  // Stateless exact scrub/replay to targetTick (0 = initial burst frame) for verification and A/B diffing.
  [[nodiscard]] static VfxSimulationSnapshot evaluateProgramAtTick(
      const asset_system::VfxProgram& program, std::uint32_t targetTick, const VfxTransform& transform = {},
      std::optional<std::uint32_t> seedOverride = std::nullopt);

  // Computes a deterministic 64-bit trajectory digest for one emitter's particles in a snapshot.
  [[nodiscard]] static std::uint64_t computeEmitterTrajectoryHash(const VfxSimulationSnapshot& snapshot,
                                                                  std::uint32_t emitterIndex) noexcept;

 private:
  struct LiveParticle {
    std::array<float, 3> position{};
    std::array<float, 3> velocity{};
    std::uint32_t birthTick = 0U;
    std::uint32_t lifeTicks = 1U;
    std::uint32_t birthSeq = 0U;
    float baseSize = 0.25f;
    float rotation = 0.0f;
    float angularVelocity = 0.0f;
    std::array<float, 3> tumbleAxis{0.0f, 1.0f, 0.0f};
    std::array<float, 4> orientation{0.0f, 0.0f, 0.0f, 1.0f};
    std::array<float, 4> baseColor{1.0f, 1.0f, 1.0f, 1.0f};
    std::uint8_t depth = 0U;
  };

  struct LiveRibbonPoint {
    std::array<float, 3> position{};
    float cumulativeArcLength = 0.0f;
    std::uint32_t birthTick = 0U;
    std::uint32_t lifeTicks = 1U;
    std::uint32_t segmentId = 1U;
  };

  struct EmitterRuntime {
    std::uint32_t nextBirthSeq = 0U;
    std::uint64_t rateAccumulatorFixed = 0U;  // fixed-point 1e6 sub-particles
    bool emissionFinished = false;
    std::vector<LiveParticle> particles;
    std::vector<LiveRibbonPoint> ribbonPoints;
    std::uint32_t nextRibbonSegmentId = 1U;
    std::uint32_t lastRibbonSampleTick = 0U;
    bool hasRibbonSample = false;
    // Spec 0291 R4: GPU compute emitter offload state (0 allocations when unused).
    std::uint32_t gpuSpawnCursor = 0U;
    std::uint32_t gpuPendingSpawnCount = 0U;
    std::uint32_t gpuPendingTicks = 0U;
    std::uint32_t gpuTicksSinceLastSpawn = 0U;
    std::uint32_t gpuEstimatedLive = 0U;
    bool gpuHasSpawned = false;
    bool gpuNeedsReset = true;
  };

  struct InstanceSlot {
    std::uint16_t slotGeneration = 1U;
    bool occupied = false;
    std::uint32_t orderId = 0U;
    std::uint32_t programKey = 0U;
    const asset_system::VfxProgram* program = nullptr;
    std::uint32_t seed = 42U;
    VfxTransform transform{};
    VfxInstanceState state = VfxInstanceState::Playing;
    bool forceLooping = false;
    bool hasEvaluatedTick0 = false;
    std::uint32_t instanceTick = 0U;
    float intensityOverride = 1.0f;
    std::array<float, 3> tintOverride{1.0f, 1.0f, 1.0f};
    std::vector<EmitterRuntime> emitters;
  };

  [[nodiscard]] static std::uint64_t encodeHandle(std::uint64_t sceneGen, std::uint16_t slotIndex,
                                                  std::uint16_t slotGen) noexcept;
  [[nodiscard]] InstanceSlot* resolveHandle(std::uint64_t handle) noexcept;
  [[nodiscard]] const InstanceSlot* resolveHandle(std::uint64_t handle) const noexcept;

  void stepOneTick();
  void stepInstanceTick(InstanceSlot& inst, std::uint32_t& worldLiveCount);

  std::uint64_t sceneGeneration_ = 1U;
  std::uint32_t maxWorldParticles_ = kDefaultMaxWorldParticles;
  std::uint32_t nextOrderId_ = 1U;
  std::uint32_t activeInstanceCount_ = 0U;
  std::uint64_t totalTicksStepped_ = 0U;
  std::uint32_t peakLiveParticles_ = 0U;
  std::uint64_t spawnRejected_ = 0U;
  std::uint64_t subEmitterSpawns_ = 0U;
  std::uint64_t collisionEvents_ = 0U;
  std::uint64_t cumulativeParticleTicks_ = 0U;
  std::uint64_t rationalAccumulator_ = 0U;
  bool offloadGpuComputeToDevice_ = false;

  std::array<InstanceSlot, kMaxInstances> slots_{};
  VfxSimulationSnapshot snapshot_{};
};

}  // namespace atlantis::runtime
