#include <atlantis/renderer/vfx_particles.h>

#include <atlantis/assert.h>

namespace atlantis::renderer {

rhi::VertexInputLayout vfxParticleVertexInputLayout() {
  rhi::VertexInputLayout layout{};
  layout.strideBytes = sizeof(float) * 4U;
  layout.attributes = {
      {.location = 0U, .offsetBytes = 0U, .format = rhi::VertexAttributeFormat::Float2},
      {.location = 1U, .offsetBytes = 8U, .format = rhi::VertexAttributeFormat::Float2},
  };
  layout.instanceStrideBytes = sizeof(VfxParticleInstance);
  layout.instanceAttributes = {
      {.location = 2U, .offsetBytes = 0U, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 3U, .offsetBytes = 16U, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 4U, .offsetBytes = 32U, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 5U, .offsetBytes = 48U, .format = rhi::VertexAttributeFormat::Float4},
  };
  return layout;
}

std::array<float, 16> vfxQuadVertices() noexcept {
  return {
      // corner.x, corner.y, uv.u, uv.v
      -0.5f, -0.5f, 0.0f, 1.0f,
       0.5f, -0.5f, 1.0f, 1.0f,
       0.5f,  0.5f, 1.0f, 0.0f,
      -0.5f,  0.5f, 0.0f, 0.0f,
  };
}

std::array<std::uint16_t, 6> vfxQuadIndices() noexcept {
  return {0U, 1U, 2U, 0U, 2U, 3U};
}

std::uint32_t recordVfxBlendRange(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                  const VfxRenderInput& vfx, std::size_t beginIdx, std::size_t endIdx) {
  if (beginIdx >= endIdx || endIdx > vfx.blendParticles.size()) return 0U;

  std::uint32_t draws = 0U;
  std::size_t cursor = beginIdx;
  while (cursor < endIdx) {
    const auto& head = vfx.blendParticles[cursor];
    rhi::Pipeline& pipeline = head.pipeline != nullptr ? *head.pipeline : vfx.blendPipeline;
    const rhi::SampledTexture& texture = head.texture != nullptr ? *head.texture : vfx.defaultWhiteTexture;
    const rhi::Sampler& sampler = head.sampler != nullptr ? *head.sampler : vfx.defaultSampler;

    std::size_t runEnd = cursor + 1U;
    while (runEnd < endIdx) {
      const auto& next = vfx.blendParticles[runEnd];
      const rhi::Pipeline* nextPipe = next.pipeline != nullptr ? next.pipeline : &vfx.blendPipeline;
      const rhi::SampledTexture* nextTex = next.texture != nullptr ? next.texture : &vfx.defaultWhiteTexture;
      const rhi::Sampler* nextSamp = next.sampler != nullptr ? next.sampler : &vfx.defaultSampler;
      if (nextPipe != &pipeline || nextTex != &texture || nextSamp != &sampler ||
          next.renderMode != head.renderMode || next.proceduralShape != head.proceduralShape ||
          next.instanceIndex != head.instanceIndex + static_cast<std::uint32_t>(runEnd - cursor)) {
        break;
      }
      ++runEnd;
    }

    const VfxParticlePushConstants push{
        .renderMode = head.renderMode,
        .premultiplyOutput = 1U,
        .proceduralShape = head.proceduralShape,
        .flags = 0U,
    };
    commandList.bindPipeline(pipeline);
    commandList.bindVertexBuffer(vfx.quadVertexBuffer);
    commandList.bindInstanceBuffer(vfx.instanceBuffer);
    commandList.bindIndexBuffer(vfx.quadIndexBuffer);
    commandList.bindUniformBuffer(cameraUniformBuffer);
    commandList.bindTexture(1U, texture, sampler);
    commandList.pushConstant(&push, sizeof(push));
    commandList.drawIndexedInstanced(kVfxQuadIndexCount, static_cast<std::uint32_t>(runEnd - cursor), 0U, 0,
                                     head.instanceIndex);
    ++draws;
    cursor = runEnd;
  }
  return draws;
}

std::uint32_t recordVfxAdditiveBatches(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                       const VfxRenderInput& vfx) {
  if (vfx.additiveBatches.empty()) return 0U;

  std::uint32_t draws = 0U;
  for (const auto& batch : vfx.additiveBatches) {
    if (batch.instanceCount == 0U) continue;
    rhi::Pipeline& pipeline = batch.pipeline != nullptr ? *batch.pipeline : vfx.additivePipeline;
    const rhi::SampledTexture& texture = batch.texture != nullptr ? *batch.texture : vfx.defaultWhiteTexture;
    const rhi::Sampler& sampler = batch.sampler != nullptr ? *batch.sampler : vfx.defaultSampler;
    const VfxParticlePushConstants push{
        .renderMode = batch.renderMode,
        .premultiplyOutput = 0U,
        .proceduralShape = batch.proceduralShape,
        .flags = 0U,
    };
    commandList.bindPipeline(pipeline);
    commandList.bindVertexBuffer(vfx.quadVertexBuffer);
    commandList.bindInstanceBuffer(vfx.instanceBuffer);
    commandList.bindIndexBuffer(vfx.quadIndexBuffer);
    commandList.bindUniformBuffer(cameraUniformBuffer);
    commandList.bindTexture(1U, texture, sampler);
    commandList.pushConstant(&push, sizeof(push));
    commandList.drawIndexedInstanced(kVfxQuadIndexCount, batch.instanceCount, 0U, 0, batch.firstInstance);
    ++draws;
  }
  return draws;
}

}  // namespace atlantis::renderer
