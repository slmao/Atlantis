#include "deferred_opaque_probe.h"

#include <atlantis/renderer/renderer.h>
#include <atlantis/rhi/command_list.h>

#include "pbr_push_constants.h"

#include <algorithm>

namespace atlantis::renderer {

void recordOpaqueMaterial(rhi::CommandList& commands, rhi::Buffer& camera, const DrawItem& item,
                          bool excludesAmbientOcclusion) {
  const auto& material = *item.material;
  commands.bindPipeline(material.pipeline());
  commands.bindUniformBuffer(camera);
  commands.bindVertexBuffer(item.mesh->vertexBuffer());
  commands.bindIndexBuffer(item.mesh->indexBuffer());

  std::uint32_t binding = 1;
  for (const auto* texture : {material.sampledTexture(), material.normalMapTexture(), material.metallicRoughnessMap(),
                              material.occlusionMap(), material.emissiveTexture()}) {
    if (texture) commands.bindTexture(binding++, *texture, *material.sampler());
  }

  PbrPushConstants constants{};
  std::ranges::copy(item.objectToWorld, constants.objectToWorld);
  std::ranges::copy(material.baseColorFactor(), constants.baseColorFactor);
  constants.metallicFactor = material.metallicFactor();
  constants.roughnessFactor = material.roughnessFactor();
  constants._pad[0] = 1.0f;
  if (material.environmentBinding() == MaterialEnvironmentBinding::Ibl)
    constants._pad[0] = excludesAmbientOcclusion ? 4.0f : 2.0f;
  std::ranges::copy(material.emissiveFactor(), constants.emissiveFactor);
  constants.alphaCutoff = material.alphaCutoff();
  commands.pushConstant(&constants, sizeof(constants));
  commands.drawIndexed(item.mesh->indexCount());
}

void recordOpaqueMaterials(rhi::CommandList& commands, rhi::Buffer& camera, std::span<const DrawItem> items,
                           std::span<const std::uint32_t> drawOrder) {
  for (const auto index : drawOrder) {
    const auto& item = items[index];
    if (item.material->alphaMode() == MaterialAlphaMode::Blend) break;
    recordOpaqueMaterial(commands, camera, item);
  }
}

void resolveOpaqueMaterials(rhi::CommandList& commands, const OpaqueProbeInput& probe,
                            rhi::Buffer& camera, rhi::Texture& depth, rhi::ShadowMap& shadow,
                            rhi::Sampler& shadowSampler, const LocalShadowInput* local,
                            const EnvironmentLighting* environment, rhi::Buffer& triangleVertices,
                            rhi::Buffer& triangleIndices, const AmbientOcclusionInput* ambientOcclusion,
                            bool blackSkyBackground) {
  commands.bindPipeline(probe.resolve);
  commands.bindUniformBuffer(camera);
  commands.bindVertexBuffer(triangleVertices);
  commands.bindIndexBuffer(triangleIndices);
  for (std::uint32_t slot = 0; slot < probe.records.size(); ++slot) {
    commands.bindTexture(slot + 1, *probe.records[slot], probe.recordSampler);
  }
  commands.bindDepthTexture(4, depth, probe.recordSampler);
  commands.bindTexture(5, shadow, shadowSampler);
  std::uint32_t next = 6;
  if (local) commands.bindTexture(next++, local->atlas, local->sampler);
  if (environment) {
    commands.bindTexture(next++, environment->prefilteredEnvironment, environment->environmentSampler);
    commands.bindTexture(next++, environment->dfgLut, environment->dfgSampler);
  }
  if (ambientOcclusion) commands.bindTexture(next, ambientOcclusion->visibility, ambientOcclusion->sampler);
  auto constants = probe.constants;
  constants.blackSkyBackground = blackSkyBackground ? 1U : 0U;
  commands.pushConstant(&constants, sizeof(constants));
  commands.drawIndexed(3);
}
}
