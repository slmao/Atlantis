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
      {.location = 6U, .offsetBytes = 64U, .format = rhi::VertexAttributeFormat::Float4},
  };
  return layout;
}

rhi::VertexInputLayout vfxRibbonVertexInputLayout() {
  return rhi::VertexInputLayout{
      .strideBytes = sizeof(VfxRibbonVertex),
      .attributes = {
          {.location = 0U, .offsetBytes = 0U, .format = rhi::VertexAttributeFormat::Float4},
          {.location = 1U, .offsetBytes = 16U, .format = rhi::VertexAttributeFormat::Float4},
          {.location = 2U, .offsetBytes = 32U, .format = rhi::VertexAttributeFormat::Float4},
      },
  };
}

rhi::VertexInputLayout vfxMeshVertexInputLayout() {
  rhi::VertexInputLayout layout{};
  layout.strideBytes = sizeof(VfxMeshVertex);
  layout.attributes = {
      {.location = 0U, .offsetBytes = 0U, .format = rhi::VertexAttributeFormat::Float3},
      {.location = 1U, .offsetBytes = 12U, .format = rhi::VertexAttributeFormat::Float3},
      {.location = 2U, .offsetBytes = 24U, .format = rhi::VertexAttributeFormat::Float2},
  };
  layout.instanceStrideBytes = sizeof(VfxMeshInstance);
  layout.instanceAttributes = {
      {.location = 3U, .offsetBytes = 0U, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 4U, .offsetBytes = 16U, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 5U, .offsetBytes = 32U, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 6U, .offsetBytes = 48U, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 7U, .offsetBytes = 64U, .format = rhi::VertexAttributeFormat::Float4},
  };
  return layout;
}

rhi::VertexInputLayout vfxGpuParticleVertexInputLayout() {
  return rhi::VertexInputLayout{
      .strideBytes = sizeof(float) * 4U,
      .attributes = {
          {.location = 0U, .offsetBytes = 0U, .format = rhi::VertexAttributeFormat::Float2},
          {.location = 1U, .offsetBytes = 8U, .format = rhi::VertexAttributeFormat::Float2},
      },
  };
}

std::array<float, 16> vfxQuadVertices() noexcept {
  return {
      -0.5f, -0.5f, 0.0f, 1.0f,
       0.5f, -0.5f, 1.0f, 1.0f,
       0.5f,  0.5f, 1.0f, 0.0f,
      -0.5f,  0.5f, 0.0f, 0.0f,
  };
}

std::array<std::uint16_t, 6> vfxQuadIndices() noexcept {
  return {0U, 1U, 2U, 0U, 2U, 3U};
}

namespace {

[[nodiscard]] std::uint32_t recordBlendSpriteSpan(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                  const VfxRenderInput& vfx,
                                                  std::span<const VfxBlendParticleRef> particles,
                                                  rhi::Pipeline& defaultPipeline, rhi::Pipeline* defaultGiPipeline,
                                                  std::size_t beginIdx, std::size_t endIdx,
                                                  const rhi::Texture* depthTarget, rhi::Buffer* giProbeParams,
                                                  rhi::Buffer* giProbeSlots) {
  if (beginIdx >= endIdx || endIdx > particles.size()) return 0U;

  const bool giAvailable = giProbeParams != nullptr && giProbeSlots != nullptr;
  auto resolvePipe = [&](const VfxBlendParticleRef& entry, bool& outUseGi) -> rhi::Pipeline* {
    if (giAvailable) {
      if (rhi::Pipeline* giPipe = entry.giPipeline != nullptr ? entry.giPipeline : defaultGiPipeline) {
        outUseGi = true;
        return giPipe;
      }
    }
    outUseGi = false;
    return entry.pipeline != nullptr ? entry.pipeline : &defaultPipeline;
  };

  std::uint32_t draws = 0U;
  std::size_t cursor = beginIdx;
  while (cursor < endIdx) {
    const auto& head = particles[cursor];
    bool headUseGi = false;
    rhi::Pipeline& pipeline = *resolvePipe(head, headUseGi);
    const rhi::SampledTexture& texture = head.texture != nullptr ? *head.texture : vfx.defaultWhiteTexture;
    const rhi::Sampler& sampler = head.sampler != nullptr ? *head.sampler : vfx.defaultSampler;

    std::size_t runEnd = cursor + 1U;
    while (runEnd < endIdx) {
      const auto& next = particles[runEnd];
      bool nextUseGi = false;
      const rhi::Pipeline* nextPipe = resolvePipe(next, nextUseGi);
      const rhi::SampledTexture* nextTex = next.texture != nullptr ? next.texture : &vfx.defaultWhiteTexture;
      const rhi::Sampler* nextSamp = next.sampler != nullptr ? next.sampler : &vfx.defaultSampler;
      if (nextPipe != &pipeline || nextTex != &texture || nextSamp != &sampler ||
          next.renderMode != head.renderMode || next.proceduralShape != head.proceduralShape ||
          next.lightingInfluence != head.lightingInfluence || next.fogInfluence != head.fogInfluence ||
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
        .lightingInfluence = head.lightingInfluence,
        .fogInfluence = head.fogInfluence,
    };
    commandList.bindPipeline(pipeline);
    commandList.bindVertexBuffer(vfx.quadVertexBuffer);
    commandList.bindInstanceBuffer(vfx.instanceBuffer);
    commandList.bindIndexBuffer(vfx.quadIndexBuffer);
    commandList.bindUniformBuffer(cameraUniformBuffer);
    commandList.bindTexture(1U, texture, sampler);
    if (depthTarget != nullptr) {
      ATLANTIS_CHECK(vfx.depthSampler != nullptr);
      commandList.bindDepthTexture(2U, *depthTarget, *vfx.depthSampler);
    }
    if (headUseGi) {
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, *giProbeParams);
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 1U, *giProbeSlots);
    }
    commandList.pushConstant(&push, sizeof(push));
    commandList.drawIndexedInstanced(kVfxQuadIndexCount, static_cast<std::uint32_t>(runEnd - cursor), 0U, 0,
                                     head.instanceIndex);
    ++draws;
    cursor = runEnd;
  }
  return draws;
}

[[nodiscard]] std::uint32_t recordAdditiveSpriteSpan(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                                     const VfxRenderInput& vfx,
                                                     std::span<const VfxAdditiveBatch> batches,
                                                     rhi::Pipeline& defaultPipeline, rhi::Pipeline* defaultGiPipeline,
                                                     const rhi::Texture* depthTarget, rhi::Buffer* giProbeParams,
                                                     rhi::Buffer* giProbeSlots) {
  if (batches.empty()) return 0U;

  const bool giAvailable = giProbeParams != nullptr && giProbeSlots != nullptr;
  std::uint32_t draws = 0U;
  for (const auto& batch : batches) {
    if (batch.instanceCount == 0U) continue;
    rhi::Pipeline* giPipe = giAvailable ? (batch.giPipeline != nullptr ? batch.giPipeline : defaultGiPipeline) : nullptr;
    const bool useGi = giPipe != nullptr;
    rhi::Pipeline& pipeline = useGi ? *giPipe : (batch.pipeline != nullptr ? *batch.pipeline : defaultPipeline);
    const rhi::SampledTexture& texture = batch.texture != nullptr ? *batch.texture : vfx.defaultWhiteTexture;
    const rhi::Sampler& sampler = batch.sampler != nullptr ? *batch.sampler : vfx.defaultSampler;
    const VfxParticlePushConstants push{
        .renderMode = batch.renderMode,
        .premultiplyOutput = 0U,
        .proceduralShape = batch.proceduralShape,
        .flags = 0U,
        .lightingInfluence = batch.lightingInfluence,
        .fogInfluence = batch.fogInfluence,
    };
    commandList.bindPipeline(pipeline);
    commandList.bindVertexBuffer(vfx.quadVertexBuffer);
    commandList.bindInstanceBuffer(vfx.instanceBuffer);
    commandList.bindIndexBuffer(vfx.quadIndexBuffer);
    commandList.bindUniformBuffer(cameraUniformBuffer);
    commandList.bindTexture(1U, texture, sampler);
    if (depthTarget != nullptr) {
      ATLANTIS_CHECK(vfx.depthSampler != nullptr);
      commandList.bindDepthTexture(2U, *depthTarget, *vfx.depthSampler);
    }
    if (useGi) {
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, *giProbeParams);
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 1U, *giProbeSlots);
    }
    commandList.pushConstant(&push, sizeof(push));
    commandList.drawIndexedInstanced(kVfxQuadIndexCount, batch.instanceCount, 0U, 0, batch.firstInstance);
    ++draws;
  }
  return draws;
}

[[nodiscard]] std::uint32_t recordRibbonSpan(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                             const VfxRenderInput& vfx, std::span<const VfxRibbonBatch> batches,
                                             std::size_t beginIdx, std::size_t endIdx,
                                             const rhi::Texture* depthTarget, rhi::Buffer* giProbeParams,
                                             rhi::Buffer* giProbeSlots) {
  if (beginIdx >= endIdx || endIdx > batches.size() || vfx.ribbonVertexBuffer == nullptr ||
      vfx.ribbonIndexBuffer == nullptr) {
    return 0U;
  }
  const bool giAvailable = giProbeParams != nullptr && giProbeSlots != nullptr;
  std::uint32_t draws = 0U;
  for (std::size_t i = beginIdx; i < endIdx; ++i) {
    const auto& batch = batches[i];
    if (batch.indexCount == 0U || batch.pipeline == nullptr) continue;
    const bool useGi = giAvailable && batch.giPipeline != nullptr;
    rhi::Pipeline& pipeline = useGi ? *batch.giPipeline : *batch.pipeline;
    const rhi::SampledTexture& texture = batch.texture != nullptr ? *batch.texture : vfx.defaultWhiteTexture;
    const rhi::Sampler& sampler = batch.sampler != nullptr ? *batch.sampler : vfx.defaultSampler;
    const VfxRibbonPushConstants push{
        .premultiplyOutput = batch.premultipliedAlpha ? 1U : 0U,
        .flags = 0U,
        .pad0 = 0U,
        .pad1 = 0U,
        .lightingInfluence = batch.lightingInfluence,
        .fogInfluence = batch.fogInfluence,
    };
    commandList.bindPipeline(pipeline);
    commandList.bindVertexBuffer(*vfx.ribbonVertexBuffer);
    commandList.bindIndexBuffer(*vfx.ribbonIndexBuffer);
    commandList.bindUniformBuffer(cameraUniformBuffer);
    commandList.bindTexture(1U, texture, sampler);
    if (depthTarget != nullptr) {
      ATLANTIS_CHECK(vfx.depthSampler != nullptr);
      commandList.bindDepthTexture(2U, *depthTarget, *vfx.depthSampler);
    }
    if (useGi) {
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, *giProbeParams);
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 1U, *giProbeSlots);
    }
    commandList.pushConstant(&push, sizeof(push));
    commandList.drawIndexed(batch.indexCount, batch.firstIndex, 0);
    ++draws;
  }
  return draws;
}

}  // namespace

std::uint32_t recordVfxBlendRange(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                  const VfxRenderInput& vfx, std::size_t beginIdx, std::size_t endIdx,
                                  rhi::Buffer* giProbeParams, rhi::Buffer* giProbeSlots) {
  return recordBlendSpriteSpan(commandList, cameraUniformBuffer, vfx, vfx.blendParticles, vfx.blendPipeline,
                               vfx.blendGiPipeline, beginIdx, endIdx, nullptr, giProbeParams, giProbeSlots);
}

std::uint32_t recordVfxAdditiveBatches(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                       const VfxRenderInput& vfx, rhi::Buffer* giProbeParams,
                                       rhi::Buffer* giProbeSlots) {
  std::uint32_t draws = recordAdditiveSpriteSpan(commandList, cameraUniformBuffer, vfx, vfx.additiveBatches,
                                                 vfx.additivePipeline, vfx.additiveGiPipeline, nullptr, giProbeParams,
                                                 giProbeSlots);
  draws += recordRibbonSpan(commandList, cameraUniformBuffer, vfx, vfx.additiveRibbonBatches,
                            0U, vfx.additiveRibbonBatches.size(), nullptr, giProbeParams, giProbeSlots);
  draws += recordVfxMeshBatches(commandList, cameraUniformBuffer, vfx, vfx.additiveMeshBatches, giProbeParams,
                                giProbeSlots);
  return draws;
}

std::uint32_t recordVfxRibbonRange(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                   const VfxRenderInput& vfx, std::span<const VfxRibbonBatch> batches,
                                   std::size_t beginIdx, std::size_t endIdx, rhi::Buffer* giProbeParams,
                                   rhi::Buffer* giProbeSlots) {
  return recordRibbonSpan(commandList, cameraUniformBuffer, vfx, batches, beginIdx, endIdx, nullptr, giProbeParams,
                          giProbeSlots);
}

std::uint32_t recordVfxMeshBatches(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                   const VfxRenderInput& vfx, std::span<const VfxMeshBatch> batches,
                                   rhi::Buffer* giProbeParams, rhi::Buffer* giProbeSlots) {
  if (batches.empty() || vfx.meshInstanceBuffer == nullptr) return 0U;
  const bool giAvailable = giProbeParams != nullptr && giProbeSlots != nullptr;
  std::uint32_t draws = 0U;
  for (const auto& batch : batches) {
    if (batch.instanceCount == 0U || batch.indexCount == 0U || batch.pipeline == nullptr ||
        batch.vertexBuffer == nullptr || batch.indexBuffer == nullptr) {
      continue;
    }
    const bool useGi = giAvailable && batch.giPipeline != nullptr;
    rhi::Pipeline& pipeline = useGi ? *batch.giPipeline : *batch.pipeline;
    const rhi::SampledTexture& texture = batch.texture != nullptr ? *batch.texture : vfx.defaultWhiteTexture;
    const rhi::Sampler& sampler = batch.sampler != nullptr ? *batch.sampler : vfx.defaultSampler;
    const VfxMeshPushConstants push{
        .premultiplyOutput = batch.premultipliedAlpha ? 1U : 0U,
        .flags = 0U,
        .pad0 = 0U,
        .pad1 = 0U,
        .lightingInfluence = batch.lightingInfluence,
        .fogInfluence = batch.fogInfluence,
    };
    commandList.bindPipeline(pipeline);
    commandList.bindVertexBuffer(*batch.vertexBuffer);
    commandList.bindInstanceBuffer(*vfx.meshInstanceBuffer);
    commandList.bindIndexBuffer(*batch.indexBuffer);
    commandList.bindUniformBuffer(cameraUniformBuffer);
    commandList.bindTexture(1U, texture, sampler);
    if (useGi) {
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, *giProbeParams);
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 1U, *giProbeSlots);
    }
    commandList.pushConstant(&push, sizeof(push));
    commandList.drawIndexedInstanced(batch.indexCount, batch.instanceCount, 0U, 0, batch.firstInstance);
    ++draws;
  }
  return draws;
}

std::uint32_t recordVfxSoftPass(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                const rhi::Texture& depthTarget, const VfxRenderInput& vfx,
                                rhi::Buffer* giProbeParams, rhi::Buffer* giProbeSlots) {
  ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "recordVfxSoftPass(): depthTarget must be sampleable");
  std::uint32_t draws = 0U;

  // Back-to-front merge of soft PremultipliedAlpha sprites and soft PremultipliedAlpha ribbons.
  std::size_t spriteIdx = 0U;
  std::size_t ribbonIdx = 0U;
  const std::size_t spriteCount = vfx.softBlendParticles.size();
  const std::size_t ribbonCount = vfx.softBlendRibbonBatches.size();
  while (spriteIdx < spriteCount || ribbonIdx < ribbonCount) {
    if (ribbonIdx >= ribbonCount) {
      ATLANTIS_CHECK(vfx.softBlendPipeline != nullptr);
      draws += recordBlendSpriteSpan(commandList, cameraUniformBuffer, vfx, vfx.softBlendParticles,
                                     *vfx.softBlendPipeline, vfx.softBlendGiPipeline, spriteIdx, spriteCount,
                                     &depthTarget, giProbeParams, giProbeSlots);
      spriteIdx = spriteCount;
    } else if (spriteIdx >= spriteCount) {
      draws += recordRibbonSpan(commandList, cameraUniformBuffer, vfx, vfx.softBlendRibbonBatches,
                                ribbonIdx, ribbonCount, &depthTarget, giProbeParams, giProbeSlots);
      ribbonIdx = ribbonCount;
    } else if (vfx.softBlendParticles[spriteIdx].sortDistanceSq >=
               vfx.softBlendRibbonBatches[ribbonIdx].sortDistanceSq) {
      const float ribDist = vfx.softBlendRibbonBatches[ribbonIdx].sortDistanceSq;
      std::size_t runEnd = spriteIdx + 1U;
      while (runEnd < spriteCount && vfx.softBlendParticles[runEnd].sortDistanceSq >= ribDist) {
        ++runEnd;
      }
      ATLANTIS_CHECK(vfx.softBlendPipeline != nullptr);
      draws += recordBlendSpriteSpan(commandList, cameraUniformBuffer, vfx, vfx.softBlendParticles,
                                     *vfx.softBlendPipeline, vfx.softBlendGiPipeline, spriteIdx, runEnd,
                                     &depthTarget, giProbeParams, giProbeSlots);
      spriteIdx = runEnd;
    } else {
      draws += recordRibbonSpan(commandList, cameraUniformBuffer, vfx, vfx.softBlendRibbonBatches,
                                ribbonIdx, ribbonIdx + 1U, &depthTarget, giProbeParams, giProbeSlots);
      ++ribbonIdx;
    }
  }

  // Soft Additive sprites and soft Additive ribbons after all Blend items.
  if (!vfx.softAdditiveBatches.empty()) {
    ATLANTIS_CHECK(vfx.softAdditivePipeline != nullptr);
    draws += recordAdditiveSpriteSpan(commandList, cameraUniformBuffer, vfx, vfx.softAdditiveBatches,
                                      *vfx.softAdditivePipeline, vfx.softAdditiveGiPipeline, &depthTarget,
                                      giProbeParams, giProbeSlots);
  }
  if (!vfx.softAdditiveRibbonBatches.empty()) {
    draws += recordRibbonSpan(commandList, cameraUniformBuffer, vfx, vfx.softAdditiveRibbonBatches,
                              0U, vfx.softAdditiveRibbonBatches.size(), &depthTarget, giProbeParams, giProbeSlots);
  }
  return draws;
}

void recordVfxGpuSimPass(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                         const rhi::Texture& depthTarget, const VfxRenderInput& vfx) {
  if (!vfx.hasGpuComputeVfx()) return;
  ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "recordVfxGpuSimPass(): depthTarget must be sampleable");
  commandList.bindComputePipeline(*vfx.gpuSimPipeline);
  commandList.bindComputeUniformBuffer(0U, cameraUniformBuffer);
  commandList.bindComputeDepthTexture(1U, depthTarget, *vfx.depthSampler);
  commandList.bindComputeStorageBuffer(2U, *vfx.gpuParamsBuffer);
  commandList.bindComputeStorageBuffer(3U, *vfx.gpuStateBuffer);
  commandList.bindComputeStorageBuffer(4U, *vfx.gpuInstanceBuffer);
  commandList.bindComputeStorageBuffer(5U, *vfx.gpuIndirectBuffer);
  for (const auto& batch : vfx.gpuBatches) {
    if (batch.slotCapacity == 0U) continue;
    const VfxGpuSimPushConstants push{
        .emitterIndex = batch.emitterParamIndex,
        .slotOffset = batch.slotOffset,
        .slotCapacity = batch.slotCapacity,
        .resetAll = batch.resetSlots ? 1U : 0U,
    };
    commandList.pushComputeConstant(&push, sizeof(push));
    const std::uint32_t groupsX = (batch.slotCapacity + 63U) / 64U;
    commandList.dispatch(groupsX, 1U, 1U);
  }
}

std::uint32_t recordVfxGpuDrawPass(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                   const VfxRenderInput& vfx, rhi::Buffer* giProbeParams,
                                   rhi::Buffer* giProbeSlots) {
  if (!vfx.hasGpuComputeVfx()) return 0U;
  const bool giAvailable = giProbeParams != nullptr && giProbeSlots != nullptr;
  std::uint32_t draws = 0U;
  // Draw PremultipliedAlpha batches first, then Additive batches.
  for (int passPhase = 0; passPhase < 2; ++passPhase) {
    const bool wantPremult = passPhase == 0;
    for (const auto& batch : vfx.gpuBatches) {
      if (batch.slotCapacity == 0U || batch.premultipliedAlpha != wantPremult) continue;
      rhi::Pipeline* giPipe = giAvailable
                                  ? (batch.giPipeline != nullptr
                                         ? batch.giPipeline
                                         : (wantPremult ? vfx.gpuBlendGiPipeline : vfx.gpuAdditiveGiPipeline))
                                  : nullptr;
      const bool useGi = giPipe != nullptr;
      rhi::Pipeline* pipe =
          useGi ? giPipe
                : (batch.pipeline != nullptr ? batch.pipeline
                                             : (wantPremult ? vfx.gpuBlendPipeline : vfx.gpuAdditivePipeline));
      if (pipe == nullptr) continue;
      const rhi::SampledTexture& texture = batch.texture != nullptr ? *batch.texture : vfx.defaultWhiteTexture;
      const rhi::Sampler& sampler = batch.sampler != nullptr ? *batch.sampler : vfx.defaultSampler;
      const VfxParticlePushConstants push{
          .renderMode = batch.renderMode,
          .premultiplyOutput = wantPremult ? 1U : 0U,
          .proceduralShape = batch.proceduralShape,
          .flags = batch.slotOffset,
          .lightingInfluence = batch.lightingInfluence,
          .fogInfluence = batch.fogInfluence,
      };
      commandList.bindPipeline(*pipe);
      commandList.bindVertexBuffer(vfx.quadVertexBuffer);
      commandList.bindIndexBuffer(vfx.quadIndexBuffer);
      commandList.bindUniformBuffer(cameraUniformBuffer);
      commandList.bindTexture(1U, texture, sampler);
      commandList.bindStorageBuffer(*vfx.gpuInstanceBuffer);
      if (useGi) {
        commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, *giProbeParams);
        commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 1U, *giProbeSlots);
      }
      commandList.pushConstant(&push, sizeof(push));
      commandList.drawIndexedIndirect(
          *vfx.gpuIndirectBuffer,
          static_cast<std::size_t>(batch.emitterParamIndex) * sizeof(VfxDrawIndexedIndirectCommand));
      ++draws;
    }
  }
  return draws;
}

}  // namespace atlantis::renderer
