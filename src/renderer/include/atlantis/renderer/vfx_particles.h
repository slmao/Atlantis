#pragma once

#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/compute_pipeline.h>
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

// Normative 20-byte DrawIndexedIndirect command payload matching VkDrawIndexedIndirectCommand (Spec 0292 R2 / ADR 0329 D1).
struct VfxDrawIndexedIndirectCommand {
  std::uint32_t indexCount = 6U;
  std::uint32_t instanceCount = 0U;
  std::uint32_t firstIndex = 0U;
  std::int32_t vertexOffset = 0;
  std::uint32_t firstInstance = 0U;
};
static_assert(sizeof(VfxDrawIndexedIndirectCommand) == 20U);

// Normative 16-byte compute push constant payload for shaders/vfx_gpu/vfx_gpu_sim.comp.slang (Spec 0291 R4).
struct VfxGpuSimPushConstants {
  std::uint32_t emitterIndex = 0U;
  std::uint32_t slotOffset = 0U;
  std::uint32_t slotCapacity = 0U;
  std::uint32_t resetAll = 0U;
};
static_assert(sizeof(VfxGpuSimPushConstants) == 16U);

// Normative 560-byte std430 per-emitter compute parameters for vfx_gpu_sim.comp.slang (Spec 0291 R4 / ADR 0328 D2).
struct VfxGpuEmitterParams {
  std::array<std::uint32_t, 4> meta0{};           // capacity, spawnBegin, spawnCount, seed
  std::array<std::uint32_t, 4> meta1{};           // tickIndex, flags, shape/col bits, lifeMin|lifeMax<<16
  std::array<float, 4> emitterPosScale{};         // worldPos.xyz, emitterScale
  std::array<float, 4> emitterNormalAndDt{};      // worldNormal.xyz, dtSeconds
  std::array<float, 4> localOffsetRadius{};       // localOffset.xyz, shapeRadius
  std::array<float, 4> coneSpeedTilt{};           // coneAngleRad, speedMin, speedMax, tiltMinRad
  std::array<float, 4> tiltSizeRot{};             // tiltMaxRad, sizeMin, sizeMax, rotMinRad
  std::array<float, 4> rotAngStretch{};           // rotMaxRad, angVelMin, angVelMax, stretchFactor
  std::array<float, 4> stretchBuoyDragHdr{};      // stretchMinLen, buoyancy, drag, hdrIntensity
  std::array<float, 4> baseColorRgba{};           // pre-tinted linear rgb + alpha
  std::array<float, 4> gravityAndTime{};          // gravity.xyz, elapsedSeconds
  std::array<float, 4> turbulenceAndVortex{};     // turbStr, turbFreq, turbScroll, vortexStr
  std::array<float, 4> vortexAndPlane{};          // vortexPull, planeY, bounce, friction
  std::array<float, 4> collisionAndFlip{};        // colRadius, depthThickness, flipCols, flipRows
  std::array<float, 4> depthExtentAndFlipFps{};   // depthW, depthH, flipFps, softFadeMeters
  std::array<std::array<float, 4>, 4> sizeLut{};  // 16 sizeOverLife samples
  std::array<std::array<float, 4>, 16> colorLut{};// 16 colorOverLife RGBA samples
};
static_assert(sizeof(VfxGpuEmitterParams) == 560U);

// Normative 64-byte per-particle persistent GPU state for vfx_gpu_sim.comp.slang (Spec 0291 R4).
struct VfxGpuParticleState {
  std::array<float, 4> posAge{0.0f, 0.0f, 0.0f, -1.0f};
  std::array<float, 4> velLife{0.0f, 0.0f, 0.0f, 1.0f};
  std::array<float, 4> sizeRotAngRand{};
  std::array<float, 4> misc{};
};
static_assert(sizeof(VfxGpuParticleState) == 64U);

// One GPU Compute simulation dispatch + corresponding vertex-SSBO instanced draw batch (Spec 0291 R4).
struct VfxGpuComputeBatch {
  std::uint32_t emitterParamIndex = 0U;
  std::uint32_t slotOffset = 0U;
  std::uint32_t slotCapacity = 0U;
  bool resetSlots = false;
  std::uint32_t renderMode = 0U;         // 0 = Billboard, 1 = StretchedBillboard
  std::uint32_t proceduralShape = 0U;    // 0..3
  bool premultipliedAlpha = true;
  rhi::Pipeline* pipeline = nullptr;     // nullptr selects gpuBlendPipeline / gpuAdditivePipeline
  rhi::Pipeline* giPipeline = nullptr;   // Spec 0336: optional WorldProbe GI variant (b10/b11 Frag RO SSBOs)
  const rhi::SampledTexture* texture = nullptr;
  const rhi::Sampler* sampler = nullptr;
  float lightingInfluence = 0.0f;
  float fogInfluence = 0.0f;
};

// One back-to-front sorted PremultipliedAlpha VFX particle entry.
struct VfxBlendParticleRef {
  float sortDistanceSq = 0.0f;
  std::uint32_t instanceIndex = 0U;
  std::uint32_t renderMode = 0U;
  std::uint32_t proceduralShape = 0U;
  rhi::Pipeline* pipeline = nullptr;             // nullptr selects default blendPipeline (or softBlendPipeline)
  rhi::Pipeline* giPipeline = nullptr;           // Spec 0336: optional WorldProbe GI variant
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
  rhi::Pipeline* giPipeline = nullptr;           // Spec 0336: optional WorldProbe GI variant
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
  rhi::Pipeline* giPipeline = nullptr;           // Spec 0336: optional WorldProbe GI variant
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
  rhi::Pipeline* giPipeline = nullptr;           // Spec 0336: optional WorldProbe GI variant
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

  // Optional GPU Compute high-density particle simulation & SSBO instanced draw (Spec 0291 R4 / ADR 0328 D2).
  // Omitted completely (0 B, 0 passes) unless hasGpuComputeVfx() is true.
  rhi::ComputePipeline* gpuSimPipeline = nullptr;
  rhi::Buffer* gpuParamsBuffer = nullptr;
  rhi::Buffer* gpuStateBuffer = nullptr;
  rhi::Buffer* gpuInstanceBuffer = nullptr;
  rhi::Buffer* gpuIndirectBuffer = nullptr;        // BufferPurpose::IndirectStorage (20 B per batch)
  rhi::Buffer* gpuIndirectInitBuffer = nullptr;    // BufferPurpose::Staging (initial {6,0,0,0,0} per batch)
  std::size_t gpuIndirectResetBytes = 0U;
  rhi::ResourceState gpuStateIncoming = rhi::ResourceState::Undefined;
  // Spec 0302 R2 / ADR 0337 D2: optional non-destructive state migration when gpuStateBuffer grows.
  rhi::Buffer* gpuPrevStateBuffer = nullptr;
  rhi::ResourceState gpuPrevStateIncoming = rhi::ResourceState::Undefined;
  std::size_t gpuStateMigrateBytes = 0U;
  rhi::HdrColorTarget* gpuHdrTarget = nullptr;
  rhi::Pipeline* gpuCopyPipeline = nullptr;        // hasDepthAttachment=true, depthTest=false, depthWrite=false
  rhi::Pipeline* gpuBlendPipeline = nullptr;       // vfx_gpu_particle (PremultipliedAlpha, depthTest=true, depthWrite=false)
  rhi::Pipeline* gpuAdditivePipeline = nullptr;    // vfx_gpu_particle (Additive, depthTest=true, depthWrite=false)
  std::span<const VfxGpuComputeBatch> gpuBatches{};

  // Spec 0336 / ADR 0370 D3: optional default WorldProbe GI fallback pipelines (b10/b11 Frag RO SSBOs).
  rhi::Pipeline* blendGiPipeline = nullptr;
  rhi::Pipeline* additiveGiPipeline = nullptr;
  rhi::Pipeline* softBlendGiPipeline = nullptr;
  rhi::Pipeline* softAdditiveGiPipeline = nullptr;
  rhi::Pipeline* gpuBlendGiPipeline = nullptr;
  rhi::Pipeline* gpuAdditiveGiPipeline = nullptr;

  [[nodiscard]] bool hasBlendPassVfx() const noexcept {
    return !blendParticles.empty() || !additiveBatches.empty() ||
           !blendRibbonBatches.empty() || !additiveRibbonBatches.empty() ||
           !blendMeshBatches.empty() || !additiveMeshBatches.empty();
  }

  [[nodiscard]] bool hasSoftVfx() const noexcept {
    return !softBlendParticles.empty() || !softAdditiveBatches.empty() ||
           !softBlendRibbonBatches.empty() || !softAdditiveRibbonBatches.empty();
  }

  [[nodiscard]] bool hasGpuComputeVfx() const noexcept {
    return !gpuBatches.empty() && gpuSimPipeline != nullptr && gpuParamsBuffer != nullptr &&
           gpuStateBuffer != nullptr && gpuInstanceBuffer != nullptr && gpuIndirectBuffer != nullptr &&
           gpuIndirectInitBuffer != nullptr && gpuIndirectResetBytes >= sizeof(VfxDrawIndexedIndirectCommand) &&
           gpuHdrTarget != nullptr && gpuCopyPipeline != nullptr && depthSampler != nullptr &&
           (gpuBlendPipeline != nullptr || gpuAdditivePipeline != nullptr);
  }

  [[nodiscard]] bool hasVisibleParticles() const noexcept {
    return hasBlendPassVfx() || hasSoftVfx() || hasGpuComputeVfx();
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

// Vertex input layout for shaders/vfx_gpu/vfx_gpu_particle:
// binding 0 (per-vertex, 16 B): loc 0 Float2 corner, loc 1 Float2 quadUv (instances fetched from vertex RO SSBO binding 9).
[[nodiscard]] rhi::VertexInputLayout vfxGpuParticleVertexInputLayout();

// 4 quad vertices (corner.xy in [-0.5, +0.5], uv.xy in [0, 1]) -> 16 floats.
[[nodiscard]] std::array<float, 16> vfxQuadVertices() noexcept;

// 6 uint16 indices forming 2 CCW triangles covering the unit quad.
[[nodiscard]] std::array<std::uint16_t, 6> vfxQuadIndices() noexcept;

// Records one contiguous range of hard-edge PremultipliedAlpha particles [beginIdx, endIdx) from blendParticles.
[[nodiscard]] std::uint32_t recordVfxBlendRange(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                const VfxRenderInput& vfx, std::size_t beginIdx, std::size_t endIdx,
                                                rhi::Buffer* giProbeParams = nullptr,
                                                rhi::Buffer* giProbeSlots = nullptr);

// Records all hard-edge state-sorted Additive VFX batches.
[[nodiscard]] std::uint32_t recordVfxAdditiveBatches(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                     const VfxRenderInput& vfx,
                                                     rhi::Buffer* giProbeParams = nullptr,
                                                     rhi::Buffer* giProbeSlots = nullptr);

// Records one range of hard-edge CPU Ribbon batches [beginIdx, endIdx).
[[nodiscard]] std::uint32_t recordVfxRibbonRange(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                 const VfxRenderInput& vfx, std::span<const VfxRibbonBatch> batches,
                                                 std::size_t beginIdx, std::size_t endIdx,
                                                 rhi::Buffer* giProbeParams = nullptr,
                                                 rhi::Buffer* giProbeSlots = nullptr);

// Records hardware-instanced 3D VFX Mesh particle batches (Spec 0290 R2 / ADR 0327 D3).
[[nodiscard]] std::uint32_t recordVfxMeshBatches(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                 const VfxRenderInput& vfx, std::span<const VfxMeshBatch> batches,
                                                 rhi::Buffer* giProbeParams = nullptr,
                                                 rhi::Buffer* giProbeSlots = nullptr);

// Records all Depth Soft Particles & Soft Ribbons inside the vfx_soft_particles pass (depthTarget in ShaderRead).
[[nodiscard]] std::uint32_t recordVfxSoftPass(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                              const rhi::Texture& depthTarget, const VfxRenderInput& vfx,
                                              rhi::Buffer* giProbeParams = nullptr,
                                              rhi::Buffer* giProbeSlots = nullptr);

// Records GPU Compute particle simulation dispatches inside vfx_gpu_sim (depthTarget in ComputeShaderSampledRead).
void recordVfxGpuSimPass(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                         const rhi::Texture& depthTarget, const VfxRenderInput& vfx);

// Records GPU Compute SSBO-driven instanced sprite batches inside vfx_gpu_particles (gpuInstanceBuffer in VertexStorageRead).
[[nodiscard]] std::uint32_t recordVfxGpuDrawPass(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                 const VfxRenderInput& vfx,
                                                 rhi::Buffer* giProbeParams = nullptr,
                                                 rhi::Buffer* giProbeSlots = nullptr);

}  // namespace atlantis::renderer
