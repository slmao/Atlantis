#pragma once

#include <atlantis/rhi/types.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>
#include <unordered_map>
#include <vector>

namespace atlantis::rhi {
class Buffer;
class ComputePipeline;
class HdrColorTarget;
class Pipeline;
class SampledTexture;
class Sampler;
}  // namespace atlantis::rhi

namespace atlantis::renderer {

struct DeferredPbrDecalsInput;
struct DeferredProbeWorldGiInput;
struct DeferredSpecularGiInput;
struct DrawItem;
class Material;
class Mesh;
struct ScreenSpaceDiffuseGiConstants;

enum class RenderPath { Forward, Deferred };

struct DeferredFrameConstants {
  std::array<float, 16> inverseRelativeProjection{};
  std::array<float, 2> inverseExtent{};
  std::uint32_t blackSkyBackground = 0;
  std::uint32_t padding = 0;
  // Spec 0315 / ADR 0349: x=strength [0,1], y=lengthMeters, z=thicknessMeters, w=distanceScale.
  std::array<float, 4> contactShadowParams{0.0f, 0.8f, 0.25f, 0.012f};
  // Spec 0335 / ADR 0369: shoreline wetness band (y <= 0 disables cleanly).
  std::array<float, 4> waterWetnessParams{0.0f, 0.0f, 0.45f, 0.16f};
  std::array<float, 4> waterWetnessBounds{0.0f, 0.0f, 0.0f, 0.0f};
};
static_assert(sizeof(DeferredFrameConstants) == 128);
static_assert(offsetof(DeferredFrameConstants, blackSkyBackground) == 72);
static_assert(offsetof(DeferredFrameConstants, contactShadowParams) == 80);
static_assert(offsetof(DeferredFrameConstants, waterWetnessParams) == 96);
static_assert(offsetof(DeferredFrameConstants, waterWetnessBounds) == 112);

struct DeferredDiffuseGiConstants {
  std::array<float, 4> projection{};
  std::array<std::uint32_t, 2> extent{};
  std::array<float, 2> projectionOffset{};
  std::array<float, 16> previousClipFromCurrentView{};
  float exposureScale = 1.0f;
  std::uint32_t frameIndex = 0;
  std::uint32_t historyValid = 0;
  std::uint32_t colorHistoryValid = 0;
};
static_assert(sizeof(DeferredDiffuseGiConstants) == 112);

struct DeferredDiffuseGiInput {
  rhi::HdrColorTarget& trace;
  rhi::HdrColorTarget* previousTrace = nullptr;
  rhi::HdrColorTarget* previousColor = nullptr;
  rhi::HdrColorTarget& composition;
  rhi::Pipeline& tracePipeline;
  rhi::Pipeline& compositionPipeline;
  rhi::Sampler* linearSampler = nullptr;
  rhi::ResourceState traceIncoming{};
  const DeferredDiffuseGiConstants& constants;
};

// Spec 0332 / ADR 0366: Selective RG16F screen-space motion vectors for moving rigid & GPU-skinned meshes.
inline constexpr std::uint32_t kMotionFlagTeleportReset = 1U << 0;
inline constexpr std::uint32_t kMotionFlagAlphaMask = 1U << 1;

struct MotionCameraUniformGpu {
  std::array<float, 16> currView{};
  std::array<float, 16> currProjection{};
  std::array<float, 16> currUnjitteredViewProj{};
  std::array<float, 16> prevUnjitteredViewProj{};
};
static_assert(sizeof(MotionCameraUniformGpu) == 256);

struct MotionDrawPushConstants {
  std::array<float, 4> currObjRow0{};
  std::array<float, 4> currObjRow1{};
  std::array<float, 4> currObjRow2{};
  std::array<float, 4> prevObjRow0{};
  std::array<float, 4> prevObjRow1{};
  std::array<float, 4> prevObjRow2{};
  std::uint32_t currJointBase = 0;
  std::uint32_t prevJointBase = 0;
  float alphaCutoff = 0.0f;
  float baseColorAlpha = 1.0f;
  std::uint32_t flags = 0;
  std::array<std::uint32_t, 3> pad{};
};
static_assert(sizeof(MotionDrawPushConstants) == 128);

struct DeferredMotionDrawItem {
  const Mesh* mesh = nullptr;
  const Material* material = nullptr;
  rhi::Pipeline* pipeline = nullptr;
  const rhi::Buffer* skinBuffer = nullptr;
  MotionDrawPushConstants push{};
};

struct DeferredMotionVectorsInput {
  rhi::HdrColorTarget& target;
  rhi::Buffer& cameraUniform;
  rhi::Buffer* jointPaletteBuffer = nullptr;
  std::span<const DeferredMotionDrawItem> draws{};
};

struct MotionTrackedCandidate {
  std::size_t drawIndex = 0;
  std::array<float, 16> prevObjectToWorld{};
  std::uint32_t currJointBase = 0;
  std::uint32_t prevJointBase = 0;
  bool teleported = false;
};

class MotionVectorTracker {
 public:
  void reset() noexcept {
    prevBodies_.clear();
    stagedBodies_.clear();
    hasStaged_ = false;
    hasPrevCamera_ = false;
    tick_ = 0;
  }

  // Evaluates moving rigid/skinned opaque/Mask draws against last committed frame without mutating history.
  [[nodiscard]] bool evaluate(std::span<const DrawItem> items,
                              const std::array<float, 16>& currView,
                              const std::array<float, 16>& currWorld,
                              std::uint64_t sceneGeneration,
                              std::uint64_t cameraIdentity,
                              std::array<float, 16>& outPrevUnjitteredViewProj,
                              std::vector<MotionTrackedCandidate>& outCandidates) const;

  // Captures current frame transforms/camera for atomic commit once submission succeeds.
  void stage(std::span<const DrawItem> items,
             const std::array<float, 16>& currUnjitteredViewProj,
             const std::array<float, 16>& currView,
             const std::array<float, 16>& currWorld,
             std::uint64_t sceneGeneration,
             std::uint64_t cameraIdentity);

  // Commits staged frame history after successful submit().
  void commitStaged() noexcept;

  // Direct stage + commit helper for unit tests and standalone callers.
  void commit(std::span<const DrawItem> items,
              const std::array<float, 16>& currUnjitteredViewProj,
              const std::array<float, 16>& currView,
              const std::array<float, 16>& currWorld,
              std::uint64_t sceneGeneration,
              std::uint64_t cameraIdentity) {
    stage(items, currUnjitteredViewProj, currView, currWorld, sceneGeneration, cameraIdentity);
    commitStaged();
  }

  [[nodiscard]] bool hasPrevCamera() const noexcept { return hasPrevCamera_; }
  [[nodiscard]] std::size_t trackedBodyCount() const noexcept { return prevBodies_.size(); }

 private:
  struct PrevEntry {
    std::array<float, 16> objectToWorld{};
    std::uint64_t lastSeenTick = 0;
  };
  struct StagedBody {
    std::uint64_t bodyId = 0;
    std::array<float, 16> objectToWorld{};
  };
  std::unordered_map<std::uint64_t, PrevEntry> prevBodies_;
  std::vector<StagedBody> stagedBodies_;
  std::array<float, 16> stagedUnjitteredViewProj_{};
  std::array<float, 16> stagedView_{};
  std::array<float, 16> stagedWorld_{};
  std::uint64_t stagedSceneGeneration_ = 0;
  std::uint64_t stagedCameraIdentity_ = 0;
  bool hasStaged_ = false;
  std::array<float, 16> prevUnjitteredViewProj_{};
  std::array<float, 16> prevView_{};
  std::array<float, 16> prevWorld_{};
  std::uint64_t sceneGeneration_ = 0;
  std::uint64_t cameraIdentity_ = 0;
  std::uint64_t tick_ = 0;
  bool hasPrevCamera_ = false;
};

// Spec 0336 / ADR 0370: pre-resolve Deferred mesh-to-terrain base blend pass parameters (112 B).
struct TerrainBaseBlendPushConstants {
  std::array<float, 16> inverseRelativeProjection{};
  std::array<float, 2> inverseExtent{};
  float heightMinY = 0.0f;
  float heightMaxY = 1.0f;
  std::array<float, 4> boundsMinMaxXZ{0.0f, 0.0f, 1.0f, 1.0f};
  std::array<float, 4> blendParams{0.6f, 0.85f, 0.35f, 0.25f};
};
static_assert(sizeof(TerrainBaseBlendPushConstants) == 112);

struct DeferredTerrainBaseBlendInput {
  rhi::Pipeline& pipeline;
  rhi::SampledTexture& heightMap;
  rhi::SampledTexture& albedoMap;
  rhi::Sampler& linearSampler;
  TerrainBaseBlendPushConstants constants{};
};

// Spec 0341 / ADR 0375: GPU-instanced procedural multi-blade foliage scatter structs & RenderGraph input.
struct FoliageSpeciesGpu {
  std::array<float, 4> sizeAndFade{};           // width, heightMin, heightMax, fadeStart
  std::array<float, 4> rangeAndWind{};          // maxDistance, windAmplitude, rootTerrainBlend, densityScale
  std::array<float, 4> baseColorAndStyle{};     // baseRgbLinear, bladeStyle (0..3)
  std::array<float, 4> tipColorAndRoughness{};  // tipRgbLinear, roughness
};
static_assert(sizeof(FoliageSpeciesGpu) == 64);

struct FoliageFieldUniformGpu {
  std::array<float, 16> viewProj{};
  std::array<float, 4> boundsMinMaxXZ{};    // minX, minZ, maxX, maxZ
  std::array<float, 4> heightAndGrid{};     // heightMinY, heightMaxY, gridSpacing, gridHalfCells
  std::array<float, 4> cameraAndOriginX{};  // camX, camY, camZ, originCellX
  std::array<float, 4> originZAndLimits{};  // originCellZ, maxInstances, globalDensity, indexCount
  std::array<float, 4> extraParams{};       // seed, minHeightFade, 0, 0
  std::array<FoliageSpeciesGpu, 4> species{};
};
static_assert(sizeof(FoliageFieldUniformGpu) == 400);

struct FoliageInstanceGpu {
  std::array<float, 3> worldPos{};
  float yaw = 0.0f;
  std::uint32_t sizePacked = 0;
  std::uint32_t rootColorRgba8 = 0;
  std::uint32_t tipColorRgba8 = 0;
  std::uint32_t styleMetaPacked = 0;
};
static_assert(sizeof(FoliageInstanceGpu) == 32);

struct FoliageDrawIndexedIndirectCommand {
  std::uint32_t indexCount = 0;
  std::uint32_t instanceCount = 0;
  std::uint32_t firstIndex = 0;
  std::int32_t vertexOffset = 0;
  std::uint32_t firstInstance = 0;
};
static_assert(sizeof(FoliageDrawIndexedIndirectCommand) == 20);

struct FoliageScatterPushConstants {
  std::array<float, 4> shadingParams{6.0f, 0.65f, 0.42f, 1.0f};
  std::array<float, 4> forwardSunDir{0.4f, 0.8f, 0.4f, 2.5f};
};
static_assert(sizeof(FoliageScatterPushConstants) == 32);

struct DeferredFoliageScatterInput {
  rhi::ComputePipeline& cullPipeline;
  rhi::Pipeline& deferredPipeline;
  rhi::Pipeline* forwardPipeline = nullptr;
  rhi::Buffer& fieldUniformBuffer;
  rhi::SampledTexture& heightMaskMap;
  rhi::SampledTexture& densityMap;
  rhi::SampledTexture& groundAlbedoMap;
  rhi::Sampler& linearSampler;
  rhi::Buffer& instanceBuffer;
  rhi::Buffer& indirectBuffer;
  rhi::Buffer& tuftVertexBuffer;
  rhi::Buffer& tuftIndexBuffer;
  std::uint32_t dispatchGroupsX = 1;
  std::uint32_t dispatchGroupsY = 1;
  FoliageScatterPushConstants pushConstants{};
};

// Borrowed per-frame view into a prepared Deferred G-buffer and resolve state.
// Renderer borrows these only during RenderGraph recording on the frame thread.
struct DeferredFrameInput {
  std::array<rhi::HdrColorTarget*, 3> records{};
  rhi::Pipeline& resolve;
  rhi::Sampler& recordSampler;
  DeferredFrameConstants constants{};
  rhi::HdrColorTarget* blendTarget = nullptr;
  rhi::Pipeline* blendCopy = nullptr;
  bool mixedMaterials = false;
  std::span<const std::uint8_t> aoReceivers{};
  const DeferredDiffuseGiInput* diffuseGi = nullptr;
  const DeferredProbeWorldGiInput* probeWorldGi = nullptr;
  const DeferredSpecularGiInput* specularGi = nullptr;
  // Spec 0320 / ADR 0354: per-draw-item WorldProbe GI pipelines for eligible MaterialAlphaMode::Blend draws.
  std::span<rhi::Pipeline* const> blendGiPipelines{};
  // Spec 0332 / ADR 0366: optional selective RG16F motion vectors pass (skipped when draws is empty).
  const DeferredMotionVectorsInput* motionVectors = nullptr;
  // Spec 0336 / ADR 0370: optional pre-resolve mesh-to-terrain base blending pass (0 B extra RT).
  const DeferredTerrainBaseBlendInput* terrainBaseBlend = nullptr;
  // Spec 0341 / ADR 0375: optional compute-culled procedural multi-blade foliage scatter (1 indirect draw).
  const DeferredFoliageScatterInput* foliageScatter = nullptr;
  // Spec 0352 / ADR 0386: optional pre-resolve Deferred PBR G-Buffer decals (3-MRT DBuffer).
  const DeferredPbrDecalsInput* pbrDecals = nullptr;
};

}  // namespace atlantis::renderer
