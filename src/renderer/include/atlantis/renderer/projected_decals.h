#pragma once

#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/rhi/types.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

namespace atlantis::renderer {

// Spec 0274 / ADR 0311: closed analytical SDF shape vocabulary for projected decals.
enum class DecalShape : std::uint8_t {
  Quad = 0,
  Ring = 1,
  DashedRing = 2,
  SoftDisc = 3,
  DashedStrip = 4,
};

// Spec 0274 / ADR 0311: closed HDR blend mode vocabulary for projected decals.
enum class DecalBlendMode : std::uint8_t {
  AlphaBlend = 0,
  Additive = 1,
};

// Normative 176-byte std430 record read by shaders/projected_decal/projected_decal.slang
// at set 0 binding 9 (vertex) and binding 10 (fragment).
struct DecalGpuRecord {
  std::array<float, 16> decalToWorld{};  // column-major OBB transform [-0.5, 0.5]^3 -> world
  std::array<float, 16> worldToDecal{};  // column-major inverse OBB transform world -> [-0.5, 0.5]^3
  std::array<float, 4> color{1.0f, 1.0f, 1.0f, 1.0f};  // linear HDR RGB + straight alpha [0, 1]
  // x: shapeKind (0..4), y: param0, z: param1, w: param2
  std::array<float, 4> shapeParams{};
  // x: normalFadeMin, y: verticalFade, z: uvScaleX, w: uvScaleY
  std::array<float, 4> fadeAndUv{0.25f, 0.15f, 1.0f, 1.0f};
};
static_assert(sizeof(DecalGpuRecord) == 176);
static_assert(offsetof(DecalGpuRecord, worldToDecal) == 64);
static_assert(offsetof(DecalGpuRecord, color) == 128);
static_assert(offsetof(DecalGpuRecord, shapeParams) == 144);
static_assert(offsetof(DecalGpuRecord, fadeAndUv) == 160);

// Normative 80-byte push constant payload for shaders/projected_decal/projected_decal.slang.
struct ProjectedDecalPushConstants {
  std::array<float, 16> inverseRelativeProjection{};
  std::array<float, 2> inverseExtent{};
  std::uint32_t firstInstance = 0;
  std::uint32_t flags = 0;
};
static_assert(sizeof(ProjectedDecalPushConstants) == 80);
static_assert(offsetof(ProjectedDecalPushConstants, inverseExtent) == 64);
static_assert(offsetof(ProjectedDecalPushConstants, firstInstance) == 72);

// One contiguous instanced draw sharing (blendMode, texture, sampler).
// `pipeline`, when non-null, supplies a distinct Pipeline/descriptor-set slot per unique
// texture within a frame (matching UiRenderHost's descriptor-set isolation contract).
struct ProjectedDecalBatch {
  std::uint32_t firstInstance = 0;
  std::uint32_t instanceCount = 0;
  DecalBlendMode blendMode = DecalBlendMode::AlphaBlend;
  const rhi::SampledTexture* texture = nullptr;  // nullptr selects defaultWhiteTexture
  const rhi::Sampler* sampler = nullptr;         // nullptr selects defaultSampler
  rhi::Pipeline* pipeline = nullptr;             // nullptr selects alphaPipeline / additivePipeline
};

// Borrowed per-frame view into prepared projected decal GPU resources (Spec 0274 R3 / ADR 0311 D2).
// Renderer borrows these only during RenderGraph recording on the frame thread.
struct ProjectedDecalsInput {
  rhi::HdrColorTarget& hdrTarget;
  // Optional Forward-path late transparent continuation target (required only when Forward + transparents + no TAA/DoF).
  rhi::HdrColorTarget* blendContinuation = nullptr;
  // Exact-load HDR copy pipeline with hasDepthAttachment == false (runs inside projected_decals).
  rhi::Pipeline& copyPipeline;
  // Exact-load HDR copy pipeline with hasDepthAttachment == true, depthTest == false, depthWrite == false
  // (runs inside Forward decal_blended_composite when blendContinuation != nullptr).
  rhi::Pipeline* blendCopyPipeline = nullptr;
  rhi::Pipeline& alphaPipeline;
  rhi::Pipeline& additivePipeline;
  rhi::Sampler& depthSampler;
  const rhi::SampledTexture& defaultWhiteTexture;
  const rhi::Sampler& defaultSampler;
  rhi::Buffer& cubeVertexBuffer;
  rhi::Buffer& cubeIndexBuffer;
  rhi::Buffer& instanceStorageBuffer;
  ProjectedDecalPushConstants pushConstants{};
  std::span<const ProjectedDecalBatch> batches{};
};

inline constexpr std::uint32_t kProjectedDecalCubeIndexCount = 36;

// Vertex input layout for shaders/projected_decal: Float3 position @ location 0, stride 12 B.
[[nodiscard]] rhi::VertexInputLayout projectedDecalVertexInputLayout();

// 8 corners of the unit cube [-0.5, +0.5]^3 (24 floats).
[[nodiscard]] std::array<float, 24> projectedDecalCubeVertices() noexcept;

// 36 uint16 indices forming 12 CCW outward-facing triangles (so CullMode::Front rasterizes back faces).
[[nodiscard]] std::array<std::uint16_t, 36> projectedDecalCubeIndices() noexcept;

// Spec 0352 / ADR 0386: surface receiver mask bits matching Deferred records[2].a (payload.a).
inline constexpr std::uint32_t kDecalReceiverTerrain = 1U << 0U;
inline constexpr std::uint32_t kDecalReceiverGeometry = 1U << 1U;
inline constexpr std::uint32_t kDecalReceiverFoliage = 1U << 2U;
inline constexpr std::uint32_t kDecalReceiverDefault = kDecalReceiverTerrain | kDecalReceiverGeometry;

// Normative 208-byte std430 record read by shaders/deferred_opaque_probe/pbr_decal_accum.slang.
struct PbrDecalGpuRecord {
  std::array<float, 16> decalToWorld{};
  std::array<float, 16> worldToDecal{};
  std::array<float, 4> baseColor{1.0f, 1.0f, 1.0f, 1.0f};  // linear albedo RGB + master opacity [0, 1]
  std::array<float, 4> shapeParams{};                      // x: shapeKind, y: p0, z: p1, w: p2
  std::array<float, 4> fadeAndUv{0.25f, 0.15f, 1.0f, 1.0f};
  std::array<float, 4> pbrFactors{0.8f, 0.0f, 1.0f, 1.0f};  // x: rough, y: metal, z: aoStrength, w: normalStrength
  float albedoWeight = 1.0f;
  float normalWeight = 1.0f;
  float pbrWeight = 1.0f;
  std::uint32_t receiverMask = kDecalReceiverDefault;
};
static_assert(sizeof(PbrDecalGpuRecord) == 208);
static_assert(offsetof(PbrDecalGpuRecord, pbrFactors) == 176);
static_assert(offsetof(PbrDecalGpuRecord, albedoWeight) == 192);
static_assert(offsetof(PbrDecalGpuRecord, receiverMask) == 204);

// One contiguous instanced PBR decal draw sharing (albedo, normal, arm) texture bindings.
struct DeferredPbrDecalBatch {
  std::uint32_t firstInstance = 0;
  std::uint32_t instanceCount = 0;
  const rhi::SampledTexture* albedoTexture = nullptr;  // nullptr selects defaultWhiteTexture
  const rhi::Sampler* albedoSampler = nullptr;
  const rhi::SampledTexture* normalTexture = nullptr;  // nullptr selects defaultFlatNormalTexture
  const rhi::Sampler* normalSampler = nullptr;
  const rhi::SampledTexture* armTexture = nullptr;     // nullptr selects defaultLinearWhiteTexture
  const rhi::Sampler* armSampler = nullptr;
  rhi::Pipeline* pipeline = nullptr;                   // distinct pipeline slot per batch for descriptor isolation
};

// Borrowed per-frame view into prepared Deferred PBR DBuffer decal GPU resources (Spec 0352 / ADR 0386).
struct DeferredPbrDecalsInput {
  std::array<rhi::HdrColorTarget*, 3> dbufferTargets{};  // [0]=albedo, [1]=normal, [2]=rma
  rhi::Pipeline& accumPipeline;
  rhi::Pipeline& applySurfacePipeline;
  rhi::Pipeline& applyShadingPipeline;
  rhi::Sampler& gbufferSampler;
  const rhi::SampledTexture& defaultWhiteTexture;
  const rhi::SampledTexture& defaultFlatNormalTexture;
  const rhi::SampledTexture& defaultLinearWhiteTexture;
  const rhi::Sampler& defaultSampler;
  rhi::Buffer& cubeVertexBuffer;
  rhi::Buffer& cubeIndexBuffer;
  rhi::Buffer& instanceStorageBuffer;
  ProjectedDecalPushConstants pushConstants{};
  std::span<const DeferredPbrDecalBatch> batches{};
};

// Records all projected decal instanced batches into commandList and returns GPU draw calls issued.
[[nodiscard]] std::uint32_t recordProjectedDecals(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                  const rhi::Texture& depthTarget,
                                                  const ProjectedDecalsInput& decals);

// Records Deferred PBR DBuffer decal instanced batches and returns GPU draw calls issued (Spec 0352).
[[nodiscard]] std::uint32_t recordDeferredPbrDecals(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                    const rhi::Texture& depthTarget,
                                                    const rhi::HdrColorTarget& shadingRecord,
                                                    const rhi::HdrColorTarget& payloadRecord,
                                                    const DeferredPbrDecalsInput& decals);

}  // namespace atlantis::renderer
