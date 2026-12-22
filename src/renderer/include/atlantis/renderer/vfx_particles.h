#pragma once

#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/types.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

namespace atlantis::renderer {

// Normative 64-byte per-instance vertex payload for shaders/vfx_particle/vfx_particle.slang (Spec 0278 R2 / ADR 0315 D3).
// Bound at vertex input binding 1 (locations 2..5, four Float4 attributes).
struct VfxParticleInstance {
  std::array<float, 4> centerWidth{};          // world center.xyz + width (m)
  std::array<float, 4> axisOrAngleHeight{};    // stretch axis.xyz (or rotation angle in .x) + height (m)
  std::array<float, 4> rgbAlpha{};             // linear HDR rgbIntensity.xyz + straight alpha [0, 1]
  std::array<float, 4> uvRect{0.0f, 0.0f, 1.0f, 1.0f};  // atlas uvOffset.xy + uvScale.xy
};
static_assert(sizeof(VfxParticleInstance) == 64U);
static_assert(offsetof(VfxParticleInstance, centerWidth) == 0U);
static_assert(offsetof(VfxParticleInstance, axisOrAngleHeight) == 16U);
static_assert(offsetof(VfxParticleInstance, rgbAlpha) == 32U);
static_assert(offsetof(VfxParticleInstance, uvRect) == 48U);

// Normative 16-byte push constant payload for shaders/vfx_particle/vfx_particle.slang.
struct VfxParticlePushConstants {
  std::uint32_t renderMode = 0U;        // 0 = Billboard, 1 = StretchedBillboard
  std::uint32_t premultiplyOutput = 1U; // 1 = PremultipliedAlpha, 0 = Additive
  std::uint32_t proceduralShape = 0U;   // 0 = Texture, 1 = SoftRadialGlow, 2 = SparkStreak, 3 = SoftSmokePuff
  std::uint32_t flags = 0U;
};
static_assert(sizeof(VfxParticlePushConstants) == 16U);

// One back-to-front sorted PremultipliedAlpha VFX particle entry for two-pointer transparent merging
// with scene Blend DrawItems (Spec 0278 R2: far smoke -> glass -> near smoke).
// Backing instances in instanceBuffer must be packed contiguously in this exact sorted order.
struct VfxBlendParticleRef {
  float sortDistanceSq = 0.0f;
  std::uint32_t instanceIndex = 0U;
  std::uint32_t renderMode = 0U;
  std::uint32_t proceduralShape = 0U;
  rhi::Pipeline* pipeline = nullptr;             // nullptr selects default blendPipeline
  const rhi::SampledTexture* texture = nullptr;  // nullptr selects defaultWhiteTexture
  const rhi::Sampler* sampler = nullptr;         // nullptr selects defaultSampler
};

// One contiguous state-sorted Additive VFX batch rendered after all Blend items (and Additive scene meshes).
struct VfxAdditiveBatch {
  std::uint32_t firstInstance = 0U;
  std::uint32_t instanceCount = 0U;
  std::uint32_t renderMode = 0U;
  std::uint32_t proceduralShape = 0U;
  rhi::Pipeline* pipeline = nullptr;             // nullptr selects default additivePipeline
  const rhi::SampledTexture* texture = nullptr;  // nullptr selects defaultWhiteTexture
  const rhi::Sampler* sampler = nullptr;         // nullptr selects defaultSampler
};

// Borrowed per-view VFX particle render input (Spec 0278 R2 / ADR 0315 D3).
// Renderer borrows these pointers strictly during RenderGraph command recording on the frame thread.
struct VfxRenderInput {
  rhi::Pipeline& blendPipeline;
  rhi::Pipeline& additivePipeline;
  const rhi::SampledTexture& defaultWhiteTexture;
  const rhi::Sampler& defaultSampler;
  rhi::Buffer& quadVertexBuffer;
  rhi::Buffer& quadIndexBuffer;
  rhi::Buffer& instanceBuffer;
  // Back-to-front sorted PremultipliedAlpha particles (contiguous in instanceBuffer starting at [0].instanceIndex).
  std::span<const VfxBlendParticleRef> blendParticles{};
  // State-sorted Additive particle batches.
  std::span<const VfxAdditiveBatch> additiveBatches{};

  [[nodiscard]] bool hasVisibleParticles() const noexcept {
    return !blendParticles.empty() || !additiveBatches.empty();
  }
};

inline constexpr std::uint32_t kVfxQuadIndexCount = 6U;

// Vertex input layout for shaders/vfx_particle:
// binding 0 (per-vertex, 16 B): loc 0 Float2 corner, loc 1 Float2 quadUv
// binding 1 (per-instance, 64 B): loc 2..5 Float4 VfxParticleInstance
[[nodiscard]] rhi::VertexInputLayout vfxParticleVertexInputLayout();

// 4 quad vertices (corner.xy in [-0.5, +0.5], uv.xy in [0, 1]) -> 16 floats.
[[nodiscard]] std::array<float, 16> vfxQuadVertices() noexcept;

// 6 uint16 indices forming 2 CCW triangles covering the unit quad.
[[nodiscard]] std::array<std::uint16_t, 6> vfxQuadIndices() noexcept;

// Records one contiguous range of PremultipliedAlpha particles [beginIdx, endIdx) from blendParticles,
// splitting automatically on render-state boundaries, and returns GPU draw calls issued.
[[nodiscard]] std::uint32_t recordVfxBlendRange(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                const VfxRenderInput& vfx, std::size_t beginIdx, std::size_t endIdx);

// Records all state-sorted Additive VFX batches and returns GPU draw calls issued.
[[nodiscard]] std::uint32_t recordVfxAdditiveBatches(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                     const VfxRenderInput& vfx);

}  // namespace atlantis::renderer
