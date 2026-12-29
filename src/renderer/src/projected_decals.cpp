#include <atlantis/renderer/projected_decals.h>

#include <atlantis/assert.h>

namespace atlantis::renderer {

rhi::VertexInputLayout projectedDecalVertexInputLayout() {
  return rhi::VertexInputLayout{
      .strideBytes = sizeof(float) * 3U,
      .attributes = {
          {.location = 0U, .offsetBytes = 0U, .format = rhi::VertexAttributeFormat::Float3},
      },
  };
}

std::array<float, 24> projectedDecalCubeVertices() noexcept {
  return {
      -0.5f, -0.5f, -0.5f,  // 0: -X -Y -Z
      +0.5f, -0.5f, -0.5f,  // 1: +X -Y -Z
      +0.5f, +0.5f, -0.5f,  // 2: +X +Y -Z
      -0.5f, +0.5f, -0.5f,  // 3: -X +Y -Z
      -0.5f, -0.5f, +0.5f,  // 4: -X -Y +Z
      +0.5f, -0.5f, +0.5f,  // 5: +X -Y +Z
      +0.5f, +0.5f, +0.5f,  // 6: +X +Y +Z
      -0.5f, +0.5f, +0.5f,  // 7: -X +Y +Z
  };
}

std::array<std::uint16_t, 36> projectedDecalCubeIndices() noexcept {
  // Right-handed outward-pointing CCW triangles (front faces under VK_FRONT_FACE_COUNTER_CLOCKWISE
  // with Y-flipped Vulkan clip space). CullMode::Front culls front faces and rasterizes back faces.
  return {
      // +Z face (normal +Z)
      4, 5, 6, 4, 6, 7,
      // -Z face (normal -Z)
      1, 0, 3, 1, 3, 2,
      // +X face (normal +X)
      5, 1, 2, 5, 2, 6,
      // -X face (normal -X)
      0, 4, 7, 0, 7, 3,
      // +Y face (normal +Y)
      7, 6, 2, 7, 2, 3,
      // -Y face (normal -Y)
      0, 1, 5, 0, 5, 4,
  };
}

std::uint32_t recordProjectedDecals(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                    const rhi::Texture& depthTarget, const ProjectedDecalsInput& decals) {
  ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "recordProjectedDecals(): depthTarget must be sampleable");
  if (decals.batches.empty()) return 0U;

  std::uint32_t drawCalls = 0U;
  const rhi::Pipeline* boundPipeline = nullptr;
  const rhi::SampledTexture* boundTexture = nullptr;
  const rhi::Sampler* boundSampler = nullptr;

  for (const ProjectedDecalBatch& batch : decals.batches) {
    if (batch.instanceCount == 0U) continue;
    rhi::Pipeline& pipeline = batch.pipeline != nullptr
                                  ? *batch.pipeline
                                  : ((batch.blendMode == DecalBlendMode::Additive) ? decals.additivePipeline
                                                                                   : decals.alphaPipeline);
    const rhi::SampledTexture& texture = batch.texture ? *batch.texture : decals.defaultWhiteTexture;
    const rhi::Sampler& sampler = batch.sampler ? *batch.sampler : decals.defaultSampler;

    const bool pipelineChanged = (boundPipeline != &pipeline);
    if (pipelineChanged) {
      commandList.bindPipeline(pipeline);
      commandList.bindUniformBuffer(cameraUniformBuffer);
      commandList.bindDepthTexture(1U, depthTarget, decals.depthSampler);
      commandList.bindStorageBuffer(decals.instanceStorageBuffer);
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, decals.instanceStorageBuffer);
      commandList.bindVertexBuffer(decals.cubeVertexBuffer);
      commandList.bindIndexBuffer(decals.cubeIndexBuffer);
      boundPipeline = &pipeline;
      boundTexture = nullptr;
      boundSampler = nullptr;
    }
    if (pipelineChanged || boundTexture != &texture || boundSampler != &sampler) {
      commandList.bindTexture(2U, texture, sampler);
      boundTexture = &texture;
      boundSampler = &sampler;
    }

    ProjectedDecalPushConstants push = decals.pushConstants;
    push.firstInstance = batch.firstInstance;
    commandList.pushConstant(&push, sizeof(push));
    commandList.drawIndexedInstanced(kProjectedDecalCubeIndexCount, batch.instanceCount, 0U, 0, 0U);
    ++drawCalls;
  }
  return drawCalls;
}

std::uint32_t recordDeferredPbrDecals(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                      const rhi::Texture& depthTarget, const rhi::HdrColorTarget& shadingRecord,
                                      const rhi::HdrColorTarget& payloadRecord,
                                      const DeferredPbrDecalsInput& decals) {
  ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "recordDeferredPbrDecals(): depthTarget must be sampleable");
  if (decals.batches.empty()) return 0U;

  std::uint32_t drawCalls = 0U;
  const rhi::Pipeline* boundPipeline = nullptr;

  for (const DeferredPbrDecalBatch& batch : decals.batches) {
    if (batch.instanceCount == 0U) continue;
    rhi::Pipeline& pipeline = batch.pipeline != nullptr ? *batch.pipeline : decals.accumPipeline;
    const rhi::SampledTexture& albedoTex = batch.albedoTexture ? *batch.albedoTexture : decals.defaultWhiteTexture;
    const rhi::Sampler& albedoSmp = batch.albedoSampler ? *batch.albedoSampler : decals.defaultSampler;
    const rhi::SampledTexture& normalTex = batch.normalTexture ? *batch.normalTexture : decals.defaultFlatNormalTexture;
    const rhi::Sampler& normalSmp = batch.normalSampler ? *batch.normalSampler : decals.defaultSampler;
    const rhi::SampledTexture& armTex = batch.armTexture ? *batch.armTexture : decals.defaultLinearWhiteTexture;
    const rhi::Sampler& armSmp = batch.armSampler ? *batch.armSampler : decals.defaultSampler;

    if (boundPipeline != &pipeline) {
      commandList.bindPipeline(pipeline);
      commandList.bindUniformBuffer(cameraUniformBuffer);
      commandList.bindDepthTexture(1U, depthTarget, decals.gbufferSampler);
      commandList.bindTexture(2U, shadingRecord, decals.gbufferSampler);
      commandList.bindTexture(3U, payloadRecord, decals.gbufferSampler);
      commandList.bindStorageBuffer(decals.instanceStorageBuffer);
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, decals.instanceStorageBuffer);
      commandList.bindVertexBuffer(decals.cubeVertexBuffer);
      commandList.bindIndexBuffer(decals.cubeIndexBuffer);
      boundPipeline = &pipeline;
    }
    commandList.bindTexture(4U, albedoTex, albedoSmp);
    commandList.bindTexture(5U, normalTex, normalSmp);
    commandList.bindTexture(6U, armTex, armSmp);

    ProjectedDecalPushConstants push = decals.pushConstants;
    push.firstInstance = batch.firstInstance;
    commandList.pushConstant(&push, sizeof(push));
    commandList.drawIndexedInstanced(kProjectedDecalCubeIndexCount, batch.instanceCount, 0U, 0, 0U);
    ++drawCalls;
  }
  return drawCalls;
}

}  // namespace atlantis::renderer
