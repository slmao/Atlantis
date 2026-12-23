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

// Normative 80-byte per-instance vertex payload for shaders/vfx_particle(_soft) (Spec 0284 R2 / Spec 0285 R2-R3).
// Bound at vertex input binding 1 (locations 2..6, five Float4 attributes).
struct VfxParticleInstance {
  std::array<float, 4> centerWidth{};                                // world center.xyz + width (m)
  std::array<float, 4> axisOrAngleHeight{};                          // stretch axis.xyz (or rotation angle in .x) + height (m)
  std::array<float, 4> rgbAlpha{};                                   // linear HDR rgbIntensity.xyz + straight alpha [0, 1]
  std::array<float, 4> uvRect{0.0f, 0.0f, 1.0f, 1.0f};               // atlas uvOffset.xy + uvScale.xy
  std::array<float, 4> nextUvAndParams{0.0f, 0.0f, 0.0f, 0.0f};      // nextCellUvOffset.xy + flipbookBlendFactor + softFadeMeters
};
static_assert(sizeof(VfxParticleInstance) == 80U);
static_assert(offsetof(VfxParticleInstance, centerWidth) == 0U);
static_assert(offsetof(VfxParticleInstance, axisOrAngleHeight) == 16U);
static_assert(offsetof(VfxParticleInstance, rgbAlpha) == 32U);
static_assert(offsetof(VfxParticleInstance, uvRect) == 48U);
static_assert(offsetof(VfxParticleInstance, nextUvAndParams) == 64U);

// Normative 48-byte per-vertex payload for shaders/vfx_ribbon(_soft) (Spec 0285 R4 / ADR 0322 D4).
struct VfxRibbonVertex {
  std::array<float, 4> positionSoftFade{};  // world position.xyz + softFadeMeters (w)
  std::array<float, 4> rgbAlpha{};          // linear HDR rgbIntensity.xyz + straight alpha [0, 1]
  std::array<float, 4> uvPad{};             // arcLengthU, crossV [0..1], 0, 0
};
static_assert(sizeof(VfxRibbonVertex) == 48U);
static_assert(offsetof(VfxRibbonVertex, positionSoftFade) == 0U);
static_assert(offsetof(VfxRibbonVertex, rgbAlpha) == 16U);
static_assert(offsetof(VfxRibbonVertex, uvPad) == 32U);

// Normative 32-byte per-vertex payload for shaders/vfx_mesh (Spec 0290 R2 / ADR 0327 D3).
struct VfxMeshVertex {
  std::array<float, 3> position{};
  std::array<float, 3> normal{};
  std::array<float, 2> uv{};
};
static_assert(sizeof(VfxMeshVertex) == 32U);
static_assert(offsetof(VfxMeshVertex, position) == 0U);
static_assert(offsetof(VfxMeshVertex, normal) == 12U);
static_assert(offsetof(VfxMeshVertex, uv) == 24U);

// Normative 80-byte per-instance payload for shaders/vfx_mesh (Spec 0290 R2 / ADR 0327 D3).
// Bound at vertex input binding 1 (locations 3..7, five Float4 attributes).
struct VfxMeshInstance {
  std::array<float, 4> posScale{};                             // world center.xyz + uniform size (m)
  std::array<float, 4> quatRot{0.0f, 0.0f, 0.0f, 1.0f};        // unit quaternion (x, y, z, w)
  std::array<float, 4> rgbAlpha{1.0f, 1.0f, 1.0f, 1.0f};       // linear HDR rgb * intensity + straight alpha
  std::array<float, 4> meshScaleRim{1.0f, 1.0f, 1.0f, 0.35f};  // meshScale.xyz + specular glint strength (.w)
  std::array<float, 4> uvRect{0.0f, 0.0f, 1.0f, 1.0f};         // atlas uvOffset.xy + uvScale.xy
};
static_assert(sizeof(VfxMeshInstance) == 80U);
static_assert(offsetof(VfxMeshInstance, posScale) == 0U);
static_assert(offsetof(VfxMeshInstance, quatRot) == 16U);
static_assert(offsetof(VfxMeshInstance, rgbAlpha) == 32U);
static_assert(offsetof(VfxMeshInstance, meshScaleRim) == 48U);
static_assert(offsetof(VfxMeshInstance, uvRect) == 64U);

// Normative 32-byte push constant payload for shaders/vfx_particle(_soft) (Spec 0289 R2 / ADR 0326 D2).
struct VfxParticlePushConstants {
  std::uint32_t renderMode = 0U;        // 0 = Billboard, 1 = StretchedBillboard
  std::uint32_t premultiplyOutput = 1U; // 1 = PremultipliedAlpha, 0 = Additive
  std::uint32_t proceduralShape = 0U;   // 0 = Texture, 1 = SoftRadialGlow, 2 = SparkStreak, 3 = SoftSmokePuff
  std::uint32_t flags = 0U;
  float lightingInfluence = 0.0f;       // [0, 1] directional + SH lighting weight
  float fogInfluence = 0.0f;            // [0, 1] scene height fog weight
  float pad0 = 0.0f;
  float pad1 = 0.0f;
};
static_assert(sizeof(VfxParticlePushConstants) == 32U);

// Normative 32-byte push constant payload for shaders/vfx_ribbon(_soft) (Spec 0289 R2 / ADR 0326 D2).
struct VfxRibbonPushConstants {
  std::uint32_t premultiplyOutput = 1U; // 1 = PremultipliedAlpha, 0 = Additive
  std::uint32_t flags = 0U;
  std::uint32_t pad0 = 0U;
  std::uint32_t pad1 = 0U;
  float lightingInfluence = 0.0f;       // [0, 1] directional + SH lighting weight
  float fogInfluence = 0.0f;            // [0, 1] scene height fog weight
  float pad2 = 0.0f;
  float pad3 = 0.0f;
};
static_assert(sizeof(VfxRibbonPushConstants) == 32U);

// Normative 32-byte push constant payload for shaders/vfx_mesh (Spec 0290 R2 / ADR 0327 D3).
struct VfxMeshPushConstants {
  std::uint32_t premultiplyOutput = 1U; // 1 = PremultipliedAlpha, 0 = Additive
  std::uint32_t flags = 0U;
  std::uint32_t pad0 = 0U;
  std::uint32_t pad1 = 0U;
  float lightingInfluence = 0.0f;       // [0, 1] directional + SH + Blinn-Phong weight
  float fogInfluence = 0.0f;            // [0, 1] scene height fog weight
  float pad2 = 0.0f;
  float pad3 = 0.0f;
};
static_assert(sizeof(VfxMeshPushConstants) == 32U);

// One back-to-front sorted PremultipliedAlpha VFX particle entry.
struct VfxBlendParticleRef {
  float sortDistanceSq = 0.0f;
  std::uint32_t instanceIndex = 0U;
  std::uint32_t renderMode = 0U;
  std::uint32_t proceduralShape = 0U;
  rhi::Pipeline* pipeline = nullptr;             // nullptr selects default blendPipeline (or softBlendPipeline)
  const rhi::SampledTexture* texture = nullptr;  // nullptr selects defaultWhiteTexture
  const rhi::Sampler* sampler = nullptr;         // nullptr selects defaultSampler
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
};

// One contiguous state-sorted Additive VFX batch.
struct VfxAdditiveBatch {
  std::uint32_t firstInstance = 0U;
  std::uint32_t instanceCount = 0U;
  std::uint32_t renderMode = 0U;
  std::uint32_t proceduralShape = 0U;
  rhi::Pipeline* pipeline = nullptr;             // nullptr selects default additivePipeline (or softAdditivePipeline)
  const rhi::SampledTexture* texture = nullptr;  // nullptr selects defaultWhiteTexture
  const rhi::Sampler* sampler = nullptr;         // nullptr selects defaultSampler
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
};

// One contiguous indexed CPU Ribbon / Trail draw batch (PremultipliedAlpha or Additive, hard or soft).
struct VfxRibbonBatch {
  float sortDistanceSq = 0.0f;
  std::uint32_t firstIndex = 0U;
  std::uint32_t indexCount = 0U;
  bool premultipliedAlpha = true;
  rhi::Pipeline* pipeline = nullptr;
  const rhi::SampledTexture* texture = nullptr;
  const rhi::Sampler* sampler = nullptr;
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
};

// One hardware-instanced 3D VFX Mesh particle batch (Spec 0290 R2 / ADR 0327 D3).
struct VfxMeshBatch {
  std::uint32_t firstInstance = 0U;
  std::uint32_t instanceCount = 0U;
  std::uint32_t indexCount = 0U;
  bool premultipliedAlpha = true;
  rhi::Buffer* vertexBuffer = nullptr;
  rhi::Buffer* indexBuffer = nullptr;
  rhi::Pipeline* pipeline = nullptr;
  const rhi::SampledTexture* texture = nullptr;
  const rhi::Sampler* sampler = nullptr;
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
};

// Borrowed per-view VFX render input (Spec 0284 R2 / Spec 0285 R2-R4 / ADR 0321-0322).
// Renderer borrows these pointers strictly during RenderGraph command recording on the frame thread.
struct VfxRenderInput {
  rhi::Pipeline& blendPipeline;
  rhi::Pipeline& additivePipeline;
  const rhi::SampledTexture& defaultWhiteTexture;
  const rhi::Sampler& defaultSampler;
  rhi::Buffer& quadVertexBuffer;
  rhi::Buffer& quadIndexBuffer;
  rhi::Buffer& instanceBuffer;

  // Hard-edge sprites rendered inside drawBlends (two-pointer merged with scene transparent meshes).
  std::span<const VfxBlendParticleRef> blendParticles{};
  std::span<const VfxAdditiveBatch> additiveBatches{};

  // Optional CPU-tessellated Ribbon / Trail vertex/index buffers and hard-edge batches (drawn in drawBlends).
  rhi::Buffer* ribbonVertexBuffer = nullptr;
  rhi::Buffer* ribbonIndexBuffer = nullptr;
  std::span<const VfxRibbonBatch> blendRibbonBatches{};
  std::span<const VfxRibbonBatch> additiveRibbonBatches{};

  // Optional hardware-instanced 3D VFX Mesh particle instance buffer and batches (Spec 0290 R2, drawn in drawBlends).
  rhi::Buffer* meshInstanceBuffer = nullptr;
  std::span<const VfxMeshBatch> blendMeshBatches{};
  std::span<const VfxMeshBatch> additiveMeshBatches{};

  // Optional Depth Soft Particles & Soft Ribbons pass (runs post-blend ONLY when hasSoftVfx() is true).
  rhi::HdrColorTarget* softHdrTarget = nullptr;
  rhi::Pipeline* softCopyPipeline = nullptr;
  const rhi::Sampler* depthSampler = nullptr;
  rhi::Pipeline* softBlendPipeline = nullptr;
  rhi::Pipeline* softAdditivePipeline = nullptr;
  std::span<const VfxBlendParticleRef> softBlendParticles{};
  std::span<const VfxAdditiveBatch> softAdditiveBatches{};
  std::span<const VfxRibbonBatch> softBlendRibbonBatches{};
  std::span<const VfxRibbonBatch> softAdditiveRibbonBatches{};

  [[nodiscard]] bool hasBlendPassVfx() const noexcept {
    return !blendParticles.empty() || !additiveBatches.empty() ||
           !blendRibbonBatches.empty() || !additiveRibbonBatches.empty() ||
           !blendMeshBatches.empty() || !additiveMeshBatches.empty();
  }

  [[nodiscard]] bool hasSoftVfx() const noexcept {
    return !softBlendParticles.empty() || !softAdditiveBatches.empty() ||
           !softBlendRibbonBatches.empty() || !softAdditiveRibbonBatches.empty();
  }

  [[nodiscard]] bool hasVisibleParticles() const noexcept {
    return hasBlendPassVfx() || hasSoftVfx();
  }
};

inline constexpr std::uint32_t kVfxQuadIndexCount = 6U;

// Vertex input layout for shaders/vfx_particle(_soft):
// binding 0 (per-vertex, 16 B): loc 0 Float2 corner, loc 1 Float2 quadUv
// binding 1 (per-instance, 80 B): loc 2..6 Float4 VfxParticleInstance
[[nodiscard]] rhi::VertexInputLayout vfxParticleVertexInputLayout();

// Vertex input layout for shaders/vfx_ribbon(_soft):
// binding 0 (per-vertex, 48 B): loc 0..2 Float4 VfxRibbonVertex
[[nodiscard]] rhi::VertexInputLayout vfxRibbonVertexInputLayout();

// Vertex input layout for shaders/vfx_mesh:
// binding 0 (per-vertex, 32 B): loc 0 Float3 pos, loc 1 Float3 normal, loc 2 Float2 uv
// binding 1 (per-instance, 80 B): loc 3..7 Float4 VfxMeshInstance
[[nodiscard]] rhi::VertexInputLayout vfxMeshVertexInputLayout();

// 4 quad vertices (corner.xy in [-0.5, +0.5], uv.xy in [0, 1]) -> 16 floats.
[[nodiscard]] std::array<float, 16> vfxQuadVertices() noexcept;

// 6 uint16 indices forming 2 CCW triangles covering the unit quad.
[[nodiscard]] std::array<std::uint16_t, 6> vfxQuadIndices() noexcept;

// Records one contiguous range of hard-edge PremultipliedAlpha particles [beginIdx, endIdx) from blendParticles.
[[nodiscard]] std::uint32_t recordVfxBlendRange(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                const VfxRenderInput& vfx, std::size_t beginIdx, std::size_t endIdx);

// Records all hard-edge state-sorted Additive VFX batches.
[[nodiscard]] std::uint32_t recordVfxAdditiveBatches(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                     const VfxRenderInput& vfx);

// Records one range of hard-edge CPU Ribbon batches [beginIdx, endIdx).
[[nodiscard]] std::uint32_t recordVfxRibbonRange(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                 const VfxRenderInput& vfx, std::span<const VfxRibbonBatch> batches,
                                                 std::size_t beginIdx, std::size_t endIdx);

// Records hardware-instanced 3D VFX Mesh particle batches (Spec 0290 R2 / ADR 0327 D3).
[[nodiscard]] std::uint32_t recordVfxMeshBatches(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                 const VfxRenderInput& vfx, std::span<const VfxMeshBatch> batches);

// Records all Depth Soft Particles & Soft Ribbons inside the vfx_soft_particles pass (depthTarget in ShaderRead).
[[nodiscard]] std::uint32_t recordVfxSoftPass(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                              const rhi::Texture& depthTarget, const VfxRenderInput& vfx);

}  // namespace atlantis::renderer
