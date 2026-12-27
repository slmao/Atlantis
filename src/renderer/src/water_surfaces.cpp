#include <atlantis/renderer/water_surfaces.h>

#include <atlantis/assert.h>

namespace atlantis::renderer {

rhi::VertexInputLayout waterSurfaceVertexInputLayout() {
  return rhi::VertexInputLayout{
      .strideBytes = sizeof(float) * 3U,
      .attributes = {
          {.location = 0U, .offsetBytes = 0U, .format = rhi::VertexAttributeFormat::Float3},
      },
  };
}

std::vector<float> waterSurfaceGridVertices() {
  std::vector<float> verts;
  verts.reserve(static_cast<std::size_t>(kWaterSurfaceGridVertexCount) * 3U);
  const float invCells = 1.0f / static_cast<float>(kWaterSurfaceGridCells);
  for (std::uint32_t iz = 0U; iz <= kWaterSurfaceGridCells; ++iz) {
    const float z = -0.5f + static_cast<float>(iz) * invCells;
    for (std::uint32_t ix = 0U; ix <= kWaterSurfaceGridCells; ++ix) {
      const float x = -0.5f + static_cast<float>(ix) * invCells;
      verts.push_back(x);
      verts.push_back(0.0f);
      verts.push_back(z);
    }
  }
  return verts;
}

std::vector<std::uint16_t> waterSurfaceGridIndices() {
  std::vector<std::uint16_t> indices;
  indices.reserve(kWaterSurfaceGridIndexCount);
  const std::uint32_t stride = kWaterSurfaceGridCells + 1U;
  for (std::uint32_t iz = 0U; iz < kWaterSurfaceGridCells; ++iz) {
    for (std::uint32_t ix = 0U; ix < kWaterSurfaceGridCells; ++ix) {
      const auto i00 = static_cast<std::uint16_t>(iz * stride + ix);
      const auto i10 = static_cast<std::uint16_t>(iz * stride + ix + 1U);
      const auto i01 = static_cast<std::uint16_t>((iz + 1U) * stride + ix);
      const auto i11 = static_cast<std::uint16_t>((iz + 1U) * stride + ix + 1U);
      // CCW +Y-facing triangles in right-handed XZ plane (z increases toward +Z).
      indices.push_back(i00);
      indices.push_back(i01);
      indices.push_back(i11);
      indices.push_back(i00);
      indices.push_back(i11);
      indices.push_back(i10);
    }
  }
  return indices;
}

std::uint32_t recordWaterSurfaces(rhi::CommandList& commandList, rhi::Buffer& cameraUniformBuffer,
                                  const rhi::HdrColorTarget& sceneColor, const rhi::Texture& depthTarget,
                                  const WaterSurfacesInput& water, const EnvironmentLighting* environmentLighting,
                                  rhi::Buffer* giProbeParams, rhi::Buffer* giProbeSlots, std::uint32_t giFlags,
                                  const rhi::HdrColorTarget* planarReflectionColor,
                                  const rhi::Sampler* planarReflectionSampler) {
  ATLANTIS_CHECK_MSG(depthTarget.isSampleable(), "recordWaterSurfaces(): depthTarget must be sampleable");
  if (water.instanceCount == 0U) return 0U;

  const WaterSurfaceBatch fallbackBatch{
      .firstInstance = water.pushConstants.firstInstance,
      .instanceCount = water.instanceCount,
      .pipeline = &water.waterPipeline,
      .giPipeline = water.waterGiPipeline,
      .normalMap = water.defaultNormalMap,
      .flowMap = water.defaultFlowMap,
  };
  const std::span<const WaterSurfaceBatch> batches =
      water.batches.empty() ? std::span<const WaterSurfaceBatch>(&fallbackBatch, 1U) : water.batches;

  const rhi::Sampler& repeatSamp =
      (water.repeatLinearSampler != nullptr) ? *water.repeatLinearSampler : water.linearSampler;
  const bool hasPlanar = planarReflectionColor != nullptr && planarReflectionSampler != nullptr;
  std::uint32_t draws = 0U;

  for (const WaterSurfaceBatch& batch : batches) {
    if (batch.instanceCount == 0U) continue;
    rhi::Pipeline* basePipe = (batch.pipeline != nullptr) ? batch.pipeline : &water.waterPipeline;
    rhi::Pipeline* giPipe = (batch.giPipeline != nullptr) ? batch.giPipeline : water.waterGiPipeline;
    const bool useGi = (giFlags & (kWaterSurfaceFlagProbeGi | kWaterSurfaceFlagSpecularGi)) != 0U &&
                       giPipe != nullptr && giProbeParams != nullptr && giProbeSlots != nullptr;
    commandList.bindPipeline(useGi ? *giPipe : *basePipe);
    commandList.bindUniformBuffer(cameraUniformBuffer);
    commandList.bindTexture(1U, sceneColor, water.linearSampler);
    commandList.bindDepthTexture(2U, depthTarget, water.depthSampler);

    WaterSurfacePushConstants push = water.pushConstants;
    push.firstInstance = batch.firstInstance;
    if (environmentLighting != nullptr) {
      commandList.bindTexture(3U, environmentLighting->prefilteredEnvironment, environmentLighting->environmentSampler);
      push.flags |= kWaterSurfaceFlagHasEnvironment;
    } else {
      ATLANTIS_CHECK_MSG(water.fallbackEnvironmentCube != nullptr,
                         "recordWaterSurfaces(): fallbackEnvironmentCube required when environmentLighting is null");
      const rhi::Sampler& fallbackSampler =
          (water.fallbackEnvironmentSampler != nullptr) ? *water.fallbackEnvironmentSampler : water.linearSampler;
      commandList.bindTexture(3U, *water.fallbackEnvironmentCube, fallbackSampler);
      push.flags &= ~kWaterSurfaceFlagHasEnvironment;
    }

    const rhi::SampledTexture* normalTex = (batch.normalMap != nullptr) ? batch.normalMap : water.defaultNormalMap;
    const rhi::SampledTexture* flowTex = (batch.flowMap != nullptr) ? batch.flowMap : water.defaultFlowMap;
    ATLANTIS_CHECK_MSG(normalTex != nullptr && flowTex != nullptr,
                       "recordWaterSurfaces(): normalMap and flowMap textures must be bound");
    commandList.bindTexture(4U, *normalTex, repeatSamp);
    commandList.bindTexture(5U, *flowTex, water.linearSampler);

    if (hasPlanar) {
      commandList.bindTexture(6U, *planarReflectionColor, *planarReflectionSampler);
      push.flags |= kWaterSurfaceFlagHasPlanarReflection;
    } else {
      const rhi::SampledTexture* fallbackPlanar =
          (water.fallbackPlanarTexture != nullptr) ? water.fallbackPlanarTexture : flowTex;
      commandList.bindTexture(6U, *fallbackPlanar, water.linearSampler);
      push.flags &= ~kWaterSurfaceFlagHasPlanarReflection;
    }

    commandList.bindStorageBuffer(water.instanceStorageBuffer);
    commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, water.instanceStorageBuffer);
    if (useGi) {
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 1U, *giProbeParams);
      commandList.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 2U, *giProbeSlots);
      push.flags |= giFlags;
    }
    commandList.bindVertexBuffer(water.gridVertexBuffer);
    commandList.bindIndexBuffer(water.gridIndexBuffer);
    commandList.pushConstant(&push, sizeof(push));
    commandList.drawIndexedInstanced(kWaterSurfaceGridIndexCount, batch.instanceCount, 0U, 0, 0U);
    ++draws;
  }
  return draws;
}

}  // namespace atlantis::renderer
