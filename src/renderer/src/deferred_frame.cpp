#include "deferred_frame_detail.h"

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/renderer/temporal_reprojection.h>
#include <atlantis/rhi/command_list.h>

#include "pbr_push_constants.h"
#include "pbr_terrain_splat_push_constants.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <fstream>
#include <unordered_map>
#include <unordered_set>

namespace atlantis::renderer {
namespace {

std::vector<std::uint32_t> readShaderWords(const std::filesystem::path& path) {
  std::ifstream stream(path, std::ios::binary | std::ios::ate);
  if (!stream) return {};
  const auto size = stream.tellg();
  if (size <= 0 || size % 4 != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(size) / 4);
  stream.seekg(0);
  if (!stream.read(reinterpret_cast<char*>(words.data()), size)) return {};
  return words;
}

bool receivesAmbientOcclusion(const DrawItem& item, bool localShadow) noexcept {
  const auto& material = *item.material;
  // Spec 0228 / ADR 0269: Deferred OpaqueRecords writes pixel-accurate alpha-tested Mask
  // depth before AO runs, so eligible PbrDirectLit+Ibl Mask surfaces receive AO like Opaque.
  if (isTransparentAlphaMode(material.alphaMode()) ||
      material.environmentBinding() != MaterialEnvironmentBinding::Ibl ||
      (material.pushConstantLayout() != MaterialPushConstantLayout::PbrDirectLit &&
       material.pushConstantLayout() != MaterialPushConstantLayout::PbrTerrainSplat &&
       material.pushConstantLayout() != MaterialPushConstantLayout::PbrTerrainSplatArray)) {
    return false;
  }
  if (material.pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplat ||
      material.pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplatArray) {
    return true;
  }
  const bool packed = material.metallicRoughnessMap() != nullptr;
  const bool materialAo = material.occlusionMap() != nullptr;
  if (packed && !materialAo) return false;
  return !(localShadow && item.localShadowPipeline && packed && materialAo && material.normalMapTexture());
}

bool mayContributeCameraDepth(const DrawItem& item, const std::array<float, 16>& clip) noexcept {
  const auto& bounds = item.mesh->localBounds();
  return !bounds || overlapsPlanarFrustum(clip, item.objectToWorld, bounds->minimum, bounds->maximum);
}

}  // namespace

void recordOpaqueMaterial(rhi::CommandList& commands, rhi::Buffer& camera, const DrawItem& item,
                          bool excludesAmbientOcclusion) {
  const auto& material = *item.material;
  commands.bindPipeline(material.pipeline());
  commands.bindUniformBuffer(camera);
  commands.bindVertexBuffer(item.mesh->vertexBuffer());
  commands.bindIndexBuffer(item.mesh->indexBuffer());

  if (material.pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplat) {
    const auto* terrain = material.terrainSplat();
    ATLANTIS_CHECK(terrain != nullptr);
    commands.bindTexture(1, *material.sampledTexture(), *material.sampler());
    commands.bindTexture(2, *terrain->macroTintMap, *material.sampler());
    commands.bindTexture(3, *terrain->layerAlbedoHeightAtlas, *material.sampler());
    commands.bindTexture(4, *terrain->layerNormalAtlas, *material.sampler());
    commands.bindTexture(5, *terrain->layerArmAtlas, *material.sampler());

    PbrTerrainSplatPushConstants constants{};
    std::ranges::copy(item.objectToWorld, constants.objectToWorld);
    std::ranges::copy(terrain->layerTiling, constants.layerTiling);
    float materialClass = 1.0f;
    if (material.environmentBinding() == MaterialEnvironmentBinding::Ibl) {
      materialClass = excludesAmbientOcclusion ? 4.0f : 2.0f;
    }
    constants.splatParams[0] = terrain->heightContrast;
    constants.splatParams[1] = terrain->macroStrength;
    constants.splatParams[2] = terrain->normalStrength;
    constants.splatParams[3] = materialClass;
    std::ranges::copy(material.baseColorFactor(), constants.baseColorFactor);
    constants.pbrFactors[0] = material.metallicFactor();
    constants.pbrFactors[1] = material.roughnessFactor();
    constants.pbrFactors[2] = terrain->meshUvTiling ? 1.0f : 0.0f;
    constants.pbrFactors[3] = 0.0f;
    commands.pushConstant(&constants, sizeof(constants));
    commands.drawIndexed(item.mesh->indexCount());
    return;
  }

  if (material.pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplatArray) {
    const auto* terrain = material.terrainSplatArray();
    ATLANTIS_CHECK(terrain != nullptr);
    commands.bindTexture(1, *material.sampledTexture(), *material.sampler());
    commands.bindTexture(2, *terrain->splatWeightMap1, *material.sampler());
    commands.bindTexture(3, *terrain->macroTintMap, *material.sampler());
    commands.bindTexture(4, *terrain->layerAlbedoHeightArray, *material.sampler());
    commands.bindTexture(5, *terrain->layerNormalArray, *material.sampler());
    commands.bindTexture(6, *terrain->layerArmArray, *material.sampler());

    PbrTerrainSplatArrayPushConstants constants{};
    std::ranges::copy(item.objectToWorld, constants.objectToWorld);
    packTerrainTilingHalves(terrain->layerTiling, constants.layerTilingHalfPacked);
    float materialClass = 1.0f;
    if (material.environmentBinding() == MaterialEnvironmentBinding::Ibl) {
      materialClass = excludesAmbientOcclusion ? 4.0f : 2.0f;
    }
    constants.splatParams[0] = terrain->heightContrast;
    constants.splatParams[1] = terrain->macroStrength;
    constants.splatParams[2] = terrain->normalStrength;
    constants.splatParams[3] = materialClass;
    constants.terrainFeatures[0] = terrain->antiTileStrength;
    constants.terrainFeatures[1] = terrain->slopeTriplanarStrength;
    constants.terrainFeatures[2] = terrain->slopeTriplanarThreshold;
    constants.terrainFeatures[3] = static_cast<float>(terrain->slopeLayerIndex);
    constants.pbrFactors[0] = material.metallicFactor();
    constants.pbrFactors[1] = material.roughnessFactor();
    constants.pbrFactors[2] = terrain->meshUvTiling ? 1.0f : 0.0f;
    constants.pbrFactors[3] = static_cast<float>(terrain->layerCount);
    commands.pushConstant(&constants, sizeof(constants));
    commands.drawIndexed(item.mesh->indexCount());
    return;
  }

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
  constants.mirrorBackfaceNormal = material.mirrorBackfaceNormal() ? 1.0f : 0.0f;
  constants.materialClass = 1.0f;
  if (material.environmentBinding() == MaterialEnvironmentBinding::Ibl) {
    constants.materialClass = excludesAmbientOcclusion ? 4.0f : 2.0f;
  }
  if (material.mirrorBackfaceNormal()) {
    constants.materialClass = (constants.materialClass == 1.0f) ? 5.0f
                            : (constants.materialClass == 2.0f) ? 6.0f
                                                                : 7.0f;
  }
  const auto& emissive = item.hasEmissiveOverride ? item.emissiveOverride : material.emissiveFactor();
  std::ranges::copy(emissive, constants.emissiveFactor);
  constants.alphaCutoff = material.alphaCutoff();
  constants.windAmplitude = item.windAmplitude;
  constants.windHeightAnchor = item.windHeightAnchor;
  constants.windFrequency = item.windFrequency;
  commands.pushConstant(&constants, sizeof(constants));
  commands.drawIndexed(item.mesh->indexCount());
}

void recordOpaqueMaterialBatch(rhi::CommandList& commands, rhi::Buffer& camera, rhi::Pipeline& instancedPipeline,
                               rhi::Buffer& instanceBuffer, const DrawItem& representative,
                               std::uint32_t instanceCount, std::uint32_t firstInstance,
                               bool excludesAmbientOcclusion, const rhi::Buffer* skinBuffer,
                               rhi::Buffer* jointPaletteBuffer) {
  const auto& material = *representative.material;
  commands.bindPipeline(instancedPipeline);
  commands.bindUniformBuffer(camera);
  if (skinBuffer != nullptr && jointPaletteBuffer != nullptr) {
    commands.bindStorageBuffer(*jointPaletteBuffer);
  }
  commands.bindVertexBuffer(representative.mesh->vertexBuffer());
  commands.bindInstanceBuffer(instanceBuffer);
  if (skinBuffer != nullptr && jointPaletteBuffer != nullptr) {
    commands.bindSecondaryVertexBuffer(*const_cast<rhi::Buffer*>(skinBuffer));
  }
  commands.bindIndexBuffer(representative.mesh->indexBuffer());

  std::uint32_t binding = 1;
  for (const auto* texture : {material.sampledTexture(), material.normalMapTexture(), material.metallicRoughnessMap(),
                              material.occlusionMap(), material.emissiveTexture()}) {
    if (texture) commands.bindTexture(binding++, *texture, *material.sampler());
  }

  PbrPushConstants constants{};
  std::ranges::copy(representative.objectToWorld, constants.objectToWorld);
  std::ranges::copy(material.baseColorFactor(), constants.baseColorFactor);
  constants.metallicFactor = material.metallicFactor();
  constants.roughnessFactor = material.roughnessFactor();
  constants.mirrorBackfaceNormal = material.mirrorBackfaceNormal() ? 1.0f : 0.0f;
  constants.materialClass = 1.0f;
  if (material.environmentBinding() == MaterialEnvironmentBinding::Ibl) {
    constants.materialClass = excludesAmbientOcclusion ? 4.0f : 2.0f;
  }
  if (material.mirrorBackfaceNormal()) {
    constants.materialClass = (constants.materialClass == 1.0f) ? 5.0f
                            : (constants.materialClass == 2.0f) ? 6.0f
                                                                : 7.0f;
  }
  std::ranges::copy(material.emissiveFactor(), constants.emissiveFactor);
  constants.alphaCutoff = material.alphaCutoff();
  constants.windAmplitude = representative.windAmplitude;
  constants.windHeightAnchor = representative.windHeightAnchor;
  constants.windFrequency = representative.windFrequency;
  commands.pushConstant(&constants, sizeof(constants));
  commands.drawIndexedInstanced(representative.mesh->indexCount(), instanceCount, 0, 0, firstInstance);
}

std::uint32_t recordOpaqueMaterials(rhi::CommandList& commands, rhi::Buffer& camera, std::span<const DrawItem> items,
                                    std::span<const std::uint32_t> drawOrder, const InstancingInput* instancing,
                                    std::uint32_t* instanceCursor, const SkinningInput* skinning,
                                    std::uint32_t* skinCursor) {
  std::uint32_t drawCalls = 0;
  std::size_t cursor = 0;
  while (cursor < drawOrder.size()) {
    const std::uint32_t index = drawOrder[cursor];
    const auto& item = items[index];
    if (isTransparentAlphaMode(item.material->alphaMode())) break;

    if (item.skinBuffer != nullptr && skinning && skinning->instanceBuffer && skinning->instanceBuffer->mappedData() &&
        skinning->jointPaletteBuffer && skinCursor && index < skinning->mainPipelinesByDrawItem.size() &&
        skinning->mainPipelinesByDrawItem[index] != nullptr) {
      rhi::Pipeline* skinPipeline = skinning->mainPipelinesByDrawItem[index];
      std::size_t runEnd = cursor + 1;
      while (runEnd < drawOrder.size()) {
        const std::uint32_t nextIdx = drawOrder[runEnd];
        const auto& nextItem = items[nextIdx];
        if (isTransparentAlphaMode(nextItem.material->alphaMode())) break;
        if (nextIdx >= skinning->mainPipelinesByDrawItem.size() ||
            skinning->mainPipelinesByDrawItem[nextIdx] != skinPipeline) {
          break;
        }
        if (nextItem.material != item.material || nextItem.mesh != item.mesh ||
            nextItem.skinBuffer != item.skinBuffer) {
          break;
        }
        ++runEnd;
      }
      const std::uint32_t count = static_cast<std::uint32_t>(runEnd - cursor);
      if (count >= 1 && count <= skinning->maxInstances && *skinCursor <= skinning->maxInstances - count) {
        const std::uint32_t firstInstance = *skinCursor;
        auto* dst = static_cast<SkinningInstanceRecord*>(skinning->instanceBuffer->mappedData()) + firstInstance;
        for (std::size_t k = 0; k < count; ++k) {
          const auto& src = items[drawOrder[cursor + k]];
          dst[k] = SkinningInstanceRecord{src.objectToWorld, src.skinJointPaletteOffset, {}};
        }
        *skinCursor += count;
        recordOpaqueMaterialBatch(commands, camera, *skinPipeline, *skinning->instanceBuffer, item, count,
                                  firstInstance, false, item.skinBuffer, skinning->jointPaletteBuffer);
        ++drawCalls;
        cursor = runEnd;
        continue;
      }
    }

    rhi::Pipeline* instPipeline =
        (item.skinBuffer == nullptr && !item.hasEmissiveOverride && instancing && instancing->instanceBuffer &&
         instancing->instanceBuffer->mappedData() && instanceCursor &&
         index < instancing->mainPipelinesByDrawItem.size())
            ? instancing->mainPipelinesByDrawItem[index]
            : nullptr;
    if (instPipeline != nullptr) {
      std::size_t runEnd = cursor + 1;
      while (runEnd < drawOrder.size()) {
        const std::uint32_t nextIdx = drawOrder[runEnd];
        const auto& nextItem = items[nextIdx];
        if (isTransparentAlphaMode(nextItem.material->alphaMode()) || nextItem.skinBuffer != nullptr ||
            nextItem.hasEmissiveOverride) {
          break;
        }
        if (nextIdx >= instancing->mainPipelinesByDrawItem.size() ||
            instancing->mainPipelinesByDrawItem[nextIdx] != instPipeline) {
          break;
        }
        if (nextItem.material != item.material || nextItem.mesh != item.mesh) break;
        if (nextItem.windAmplitude != item.windAmplitude || nextItem.windHeightAnchor != item.windHeightAnchor ||
            nextItem.windFrequency != item.windFrequency) {
          break;
        }
        ++runEnd;
      }
      const std::uint32_t count = static_cast<std::uint32_t>(runEnd - cursor);
      if (count >= 2 && count <= instancing->maxInstances && *instanceCursor <= instancing->maxInstances - count) {
        const std::uint32_t firstInstance = *instanceCursor;
        auto* dst = static_cast<std::byte*>(instancing->instanceBuffer->mappedData()) +
                    static_cast<std::size_t>(firstInstance) * (sizeof(float) * 16);
        for (std::size_t k = 0; k < count; ++k) {
          std::memcpy(dst + k * (sizeof(float) * 16), items[drawOrder[cursor + k]].objectToWorld.data(),
                      sizeof(float) * 16);
        }
        *instanceCursor += count;
        recordOpaqueMaterialBatch(commands, camera, *instPipeline, *instancing->instanceBuffer, item, count,
                                  firstInstance);
        ++drawCalls;
        cursor = runEnd;
        continue;
      }
    }

    recordOpaqueMaterial(commands, camera, item);
    ++drawCalls;
    ++cursor;
  }
  return drawCalls;
}

bool MotionVectorTracker::evaluate(std::span<const DrawItem> items,
                                   const std::array<float, 16>& currView,
                                   const std::array<float, 16>& currWorld,
                                   std::uint64_t sceneGeneration,
                                   std::uint64_t cameraIdentity,
                                   std::array<float, 16>& outPrevUnjitteredViewProj,
                                   std::vector<MotionTrackedCandidate>& outCandidates) const {
  outCandidates.clear();
  if (!hasPrevCamera_ || sceneGeneration != sceneGeneration_ || cameraIdentity != cameraIdentity_ ||
      temporalCut(prevWorld_, currWorld, prevView_, currView)) {
    return false;
  }
  outPrevUnjitteredViewProj = prevUnjitteredViewProj_;
  for (std::size_t i = 0; i < items.size(); ++i) {
    const DrawItem& item = items[i];
    if (item.mesh == nullptr || item.material == nullptr || isTransparentAlphaMode(item.material->alphaMode())) {
      continue;
    }
    if (item.dynamicBodyId == 0U && item.skinBuffer == nullptr) continue;

    bool prevFound = false;
    std::array<float, 16> prevM = item.objectToWorld;
    if (item.dynamicBodyId != 0U) {
      if (const auto it = prevBodies_.find(item.dynamicBodyId); it != prevBodies_.end()) {
        prevFound = true;
        prevM = it->second.objectToWorld;
      }
    }
    bool rigidMoved = false;
    if (prevFound) {
      for (std::size_t k = 0; k < 16U; ++k) {
        if (std::fabs(item.objectToWorld[k] - prevM[k]) > 1e-5f) {
          rigidMoved = true;
          break;
        }
      }
    }
    const bool skinMoved =
        item.skinBuffer != nullptr && item.prevSkinJointPaletteOffset != item.skinJointPaletteOffset;
    if (!rigidMoved && !skinMoved) continue;

    bool teleported = false;
    if (rigidMoved) {
      const float dx = item.objectToWorld[12] - prevM[12];
      const float dy = item.objectToWorld[13] - prevM[13];
      const float dz = item.objectToWorld[14] - prevM[14];
      teleported = (dx * dx + dy * dy + dz * dz) > 64.0f;  // > 8.0 m single-frame jump
    }
    outCandidates.push_back(MotionTrackedCandidate{
        .drawIndex = i,
        .prevObjectToWorld = prevM,
        .currJointBase = item.skinJointPaletteOffset,
        .prevJointBase = item.prevSkinJointPaletteOffset,
        .teleported = teleported,
    });
  }
  return true;
}

void MotionVectorTracker::stage(std::span<const DrawItem> items,
                                const std::array<float, 16>& currUnjitteredViewProj,
                                const std::array<float, 16>& currView,
                                const std::array<float, 16>& currWorld,
                                std::uint64_t sceneGeneration,
                                std::uint64_t cameraIdentity) {
  stagedBodies_.clear();
  for (const DrawItem& item : items) {
    if (item.dynamicBodyId == 0U || item.mesh == nullptr || item.material == nullptr ||
        isTransparentAlphaMode(item.material->alphaMode())) {
      continue;
    }
    stagedBodies_.push_back(StagedBody{item.dynamicBodyId, item.objectToWorld});
  }
  stagedUnjitteredViewProj_ = currUnjitteredViewProj;
  stagedView_ = currView;
  stagedWorld_ = currWorld;
  stagedSceneGeneration_ = sceneGeneration;
  stagedCameraIdentity_ = cameraIdentity;
  hasStaged_ = true;
}

void MotionVectorTracker::commitStaged() noexcept {
  if (!hasStaged_) return;
  if (stagedSceneGeneration_ != sceneGeneration_) {
    prevBodies_.clear();
    tick_ = 0;
  }
  ++tick_;
  for (const StagedBody& b : stagedBodies_) {
    prevBodies_[b.bodyId] = PrevEntry{b.objectToWorld, tick_};
  }
  std::erase_if(prevBodies_, [curTick = tick_](const auto& kv) { return kv.second.lastSeenTick < curTick; });
  prevUnjitteredViewProj_ = stagedUnjitteredViewProj_;
  prevView_ = stagedView_;
  prevWorld_ = stagedWorld_;
  sceneGeneration_ = stagedSceneGeneration_;
  cameraIdentity_ = stagedCameraIdentity_;
  hasPrevCamera_ = true;
  hasStaged_ = false;
}

std::uint32_t recordMotionVectors(rhi::CommandList& commands, const DeferredMotionVectorsInput& motion) {
  std::uint32_t drawCalls = 0;
  for (const DeferredMotionDrawItem& draw : motion.draws) {
    if (draw.mesh == nullptr || draw.material == nullptr || draw.pipeline == nullptr) continue;
    if (draw.skinBuffer != nullptr && motion.jointPaletteBuffer == nullptr) continue;
    commands.bindPipeline(*draw.pipeline);
    commands.bindUniformBuffer(motion.cameraUniform);
    if (draw.skinBuffer != nullptr) {
      commands.bindStorageBuffer(*motion.jointPaletteBuffer);
      commands.bindSecondaryVertexBuffer(*const_cast<rhi::Buffer*>(draw.skinBuffer));
    }
    if ((draw.push.flags & kMotionFlagAlphaMask) != 0U && draw.material->sampledTexture() != nullptr &&
        draw.material->sampler() != nullptr) {
      commands.bindTexture(1, *draw.material->sampledTexture(), *draw.material->sampler());
    }
    commands.bindVertexBuffer(draw.mesh->vertexBuffer());
    commands.bindIndexBuffer(draw.mesh->indexBuffer());
    commands.pushConstant(&draw.push, sizeof(draw.push));
    commands.drawIndexed(draw.mesh->indexCount());
    ++drawCalls;
  }
  return drawCalls;
}

void resolveOpaqueMaterials(rhi::CommandList& commands, const DeferredFrameInput& deferred,
                            rhi::Buffer& camera, rhi::Texture& depth, rhi::ShadowMap& shadow,
                            rhi::Sampler& shadowSampler, const LocalShadowInput* local,
                            const EnvironmentLighting* environment, rhi::Buffer& triangleVertices,
                            rhi::Buffer& triangleIndices, const AmbientOcclusionInput* ambientOcclusion,
                            bool blackSkyBackground,
                            const std::array<const rhi::HdrColorTarget*, 3>* resolvedRecords) {
  const auto* pw = deferred.probeWorldGi;
  commands.bindPipeline((pw && pw->resolvePipeline != nullptr) ? *pw->resolvePipeline : deferred.resolve);
  commands.bindUniformBuffer(camera);
  commands.bindVertexBuffer(triangleVertices);
  commands.bindIndexBuffer(triangleIndices);
  for (std::uint32_t slot = 0; slot < deferred.records.size(); ++slot) {
    const rhi::HdrColorTarget* rec = resolvedRecords ? (*resolvedRecords)[slot] : deferred.records[slot];
    commands.bindTexture(slot + 1, *rec, deferred.recordSampler);
  }
  commands.bindDepthTexture(4, depth, deferred.recordSampler);
  commands.bindTexture(5, shadow, shadowSampler);
  std::uint32_t next = 6;
  if (local) commands.bindTexture(next++, local->atlas, local->sampler);
  if (environment) {
    commands.bindTexture(next++, environment->prefilteredEnvironment, environment->environmentSampler);
    commands.bindTexture(next++, environment->dfgLut, environment->dfgSampler);
  }
  if (ambientOcclusion) commands.bindTexture(next, ambientOcclusion->visibility, ambientOcclusion->sampler);
  if (pw) {
    const bool hasSurfel = pw->surfel.maintainPipeline != nullptr && pw->surfel.tileIndexBuffer != nullptr &&
                           pw->surfel.poolBuffer != nullptr && pw->surfel.tilesX > 0U && pw->surfel.tilesY > 0U;
    const bool hasScreen = !hasSurfel && pw->screenProbeUpdatePipeline != nullptr &&
                           pw->screenParamsBuffer != nullptr && pw->currScreenProbeBuffer != nullptr &&
                           pw->screenTilesX > 0U && pw->screenTilesY > 0U;
    rhi::Buffer& b12 = hasSurfel ? *pw->surfel.tileIndexBuffer
                                 : (hasScreen ? *pw->screenParamsBuffer : pw->paramsBuffer);
    rhi::Buffer& b13 = hasSurfel ? *pw->surfel.poolBuffer
                                 : ((hasScreen && pw->screenProbeFilterPipeline != nullptr &&
                                     pw->filteredScreenProbeBuffer != nullptr)
                                        ? *pw->filteredScreenProbeBuffer
                                        : (hasScreen ? *pw->currScreenProbeBuffer : pw->paramsBuffer));
    commands.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding, pw->paramsBuffer);
    commands.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 1U, pw->currProbeBuffer);
    commands.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 2U, b12);
    commands.bindFragmentStorageBuffer(rhi::kFragmentStorageBufferBaseBinding + 3U, b13);
  }
  auto constants = deferred.constants;
  constants.blackSkyBackground = blackSkyBackground ? 1U : 0U;
  if (pw) constants.padding = static_cast<std::uint32_t>(pw->debugMode);
  commands.pushConstant(&constants, sizeof(constants));
  commands.drawIndexed(3);
}

void SceneRenderPipeline::reportRenderPath(std::string_view view, rhi::Extent2D extent, RenderPath request,
                                           bool deferred, std::string_view reason, std::uint64_t bytes) {
  ATLANTIS_LOG_INFO("Render path view={} extent={}x{} requested={} effective={} reason={} extra_bytes={}", view,
                    extent.width, extent.height, request == RenderPath::Deferred ? "deferred" : "forward",
                    deferred ? "deferred" : "forward", reason, bytes);
}

std::string_view SceneRenderPipeline::deferredRefusal(const ViewEffectsSettings& effects,
                                                      rhi::Extent2D extent) noexcept {
  if (extent.width == 0 || extent.height == 0 || std::uint64_t{extent.width} * extent.height > 1920ULL * 1080ULL)
    return "extent";
  if (effects.screenSpaceDiffuseGi && effects.depthOfField.active) return "effect-ssgi-dof";
  return "";
}

bool SceneRenderPipeline::supportsDeferredGi(std::span<const DrawItem> items) noexcept {
  return std::ranges::any_of(items, [](const auto& item) {
    return !isTransparentAlphaMode(item.material->alphaMode()) &&
           (item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrDirectLit ||
            item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplat ||
            item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplatArray);
  });
}

std::string SceneRenderPipeline::deferredMaterialShader(const Material& material, bool pointReceiver) {
  using Layout = MaterialPushConstantLayout;
  const bool normal = material.normalMapTexture() != nullptr;
  std::string name;
  switch (material.pushConstantLayout()) {
    case Layout::PbrDirectLit: {
      const unsigned key = (normal ? 1U : 0U) | (material.metallicRoughnessMap() ? 2U : 0U) |
                           (material.occlusionMap() ? 4U : 0U);
      return "deferred/records_" + std::to_string(key);
    }
    case Layout::PbrTerrainSplat:
      return "deferred/terrain_splat";
    case Layout::PbrTerrainSplatArray:
      return "deferred/terrain_splat_array";
    case Layout::ObjectToWorldOnly:
      if (material.isLitTextured()) {
        name = pointReceiver ? "local_shadow/lit_textured" : "lit_textured";
      } else {
        name = material.sampledTexture() ? "textured_quad" : "minimal_mesh";
      }
      break;
    case Layout::PbrClearcoat:
      name = "pbr_clearcoat_ibl";
      break;
    case Layout::PbrSheen:
      name = "pbr_sheen_ibl";
      break;
    case Layout::PbrAnisotropic:
      name = "pbr_anisotropic_ibl";
      break;
  }
  return "deferred/passthrough/" + name + (normal ? "_normal_map" : "");
}

std::string_view SceneRenderPipeline::describeAo(bool requested, const AmbientOcclusionInput* input) noexcept {
  if (!requested) return "off";
  if (!input) return "none";
  return input->depth ? "filtered" : "main";
}

void SceneRenderPipeline::classifyDeferredAo(DeferredAoDraws& draws, std::span<const DrawItem> items,
                                             const ViewCameraState& camera, bool localShadow,
                                             rhi::Extent2D jitterExtent) {
  const auto unjitteredClip = cameraViewProjection(camera.view, camera.projection);
  const auto clip = jitterExtent.isZero()
                        ? unjitteredClip
                        : temporalFrustumClip(unjitteredClip, static_cast<float>(jitterExtent.width),
                                              static_cast<float>(jitterExtent.height));
  draws.receivers.resize(items.size());
  draws.depthCasters.clear();
  bool anyReceiver = false;
  bool filteredDepth = false;
  for (std::size_t index = 0; index < items.size(); ++index) {
    const auto& item = items[index];
    const auto& material = *item.material;
    const bool receives = receivesAmbientOcclusion(item, localShadow);
    draws.receivers[index] = receives ? 1U : 0U;
    anyReceiver |= receives;
    if (filteredDepth || isTransparentAlphaMode(material.alphaMode())) continue;
    // Spec 0228 / ADR 0269: PbrDirectLit Mask draws already populate deferred_depth with
    // alpha-tested geometry, so only visible non-PbrDirectLit passthrough draws need Filtered.
    if (material.pushConstantLayout() != MaterialPushConstantLayout::PbrDirectLit &&
        material.pushConstantLayout() != MaterialPushConstantLayout::PbrTerrainSplat &&
        material.pushConstantLayout() != MaterialPushConstantLayout::PbrTerrainSplatArray &&
        mayContributeCameraDepth(item, clip)) {
      filteredDepth = true;
    }
  }
  draws.depthMode = DeferredAoDepth::None;
  if (!anyReceiver) return;
  draws.depthMode = filteredDepth ? DeferredAoDepth::Filtered : DeferredAoDepth::Main;
  if (filteredDepth) {
    for (std::uint32_t index = 0; index < items.size(); ++index) {
      const auto& item = items[index];
      if (item.material->alphaMode() == MaterialAlphaMode::Opaque && mayContributeCameraDepth(item, clip)) {
        draws.depthCasters.push_back(index);
      }
    }
  }
}

std::string_view SceneRenderPipeline::buildDeferredTargets(DeferredTargets& target, rhi::Extent2D extent, bool blend,
                                                           unsigned lighting, std::uint64_t room, bool isolated,
                                                           DeferredAoDepth ao, std::uint64_t ordinaryDepthBytes,
                                                           bool wantsMotion) {
  const auto aoBudget =
      (ao == DeferredAoDepth::Filtered ? 38ULL : ao == DeferredAoDepth::Main ? 27ULL : 0ULL) * 1024 * 1024;
  rhi::AllocationLimit budget{isolated ? room : std::min(room, kDeferredSettledBudget + ordinaryDepthBytes)};
  const auto charge = [&]() {
    target.imageBytes += budget.committedBytes;
    budget.maxBytes -= budget.committedBytes;
  };
  auto depth = device_->createTexture(
      {.extent = extent, .sampled = true, .debugName = ATL_DEBUG_NAME("deferred_depth"), .allocation = &budget});
  if (depth.isErr()) {
    if (depth.error() == rhi::TextureCreateError::BudgetExceeded) return "budget";
    if (depth.error() == rhi::TextureCreateError::AllocationFailed) return "allocation-depth";
    return "sampled-depth";
  }
  target.depthBytes = budget.committedBytes;
  charge();
  target.depth = std::move(depth.value());

  // Spec 0330 / ADR 0364: live Deferred views alias DeferredBlend into the shared transient HDR pool
  // instead of allocating a dedicated deferred_blend_hdr image (isolated captures keep their own target).
  target.hasBlend = blend;
  constexpr std::array names{"opaque_surface", "opaque_shading", "opaque_payload", "deferred_blend_hdr"};
  const std::size_t targetCount = (blend && isolated) ? names.size() : target.records.size();
  for (std::size_t slot = 0; slot < targetCount; ++slot) {
    auto result = device_->createHdrColorTarget(
        {.extent = extent, .debugName = ATL_DEBUG_NAME(names[slot]), .allocation = &budget});
    if (result.isErr()) {
      if (result.error() == rhi::HdrColorTargetCreateError::BudgetExceeded) return "budget";
      if (result.error() == rhi::HdrColorTargetCreateError::FormatFeaturesUnsupported) return "format";
      return "allocation";
    }
    charge();
    if (slot < target.records.size()) {
      target.records[slot] = std::move(result.value());
    } else {
      target.blend = std::move(result.value());
    }
  }
  auto sampler = device_->createSampler({});
  if (sampler.isErr()) return "allocation";
  target.sampler = std::move(sampler.value());

  // Spec 0332 / ADR 0366: allocate RG16F motion vectors target (7.91 MiB @ 1080p) inside existing settled budget.
  // Soft fallback if shaders or budget are unavailable: Deferred continues with motionValid = 0.
  if (!isolated && wantsMotion && shaders_.findArtifact("deferred/motion_vectors_rigid") != nullptr &&
      shaders_.findArtifact("deferred/motion_vectors_rigid_mask") != nullptr &&
      shaders_.findArtifact("deferred/motion_vectors_skinned") != nullptr) {
    auto mvTarget = device_->createHdrColorTarget({.extent = extent,
                                                   .format = rhi::HdrFormat::Rg16Float,
                                                   .debugName = ATL_DEBUG_NAME("deferred_motion_vectors"),
                                                   .allocation = &budget});
    if (mvTarget.isOk()) {
      const std::uint64_t mvTargetBytes = budget.committedBytes;
      charge();
      auto mvUbo = device_->createBuffer({.purpose = rhi::BufferPurpose::Uniform,
                                          .sizeBytes = sizeof(MotionCameraUniformGpu),
                                          .debugName = ATL_DEBUG_NAME("deferred_motion_camera_ubo"),
                                          .allocation = &budget});
      if (mvUbo.isOk()) {
        const std::uint64_t mvUboBytes = budget.committedBytes;
        charge();
        target.motion.target = std::move(mvTarget.value());
        target.motion.cameraUniform = std::move(mvUbo.value());
        target.motion.bytes = mvTargetBytes + mvUboBytes;
      }
    }
  }

  if (ao != DeferredAoDepth::None) {
    const auto aoRoom = std::min<std::uint64_t>(aoBudget, room - target.imageBytes);
    const auto refusal =
        prepareDeferredAmbientOcclusionTargets(target.ao, extent, ao == DeferredAoDepth::Filtered, isolated, &aoRoom);
    target.imageBytes += target.ao.allocationBytes;
    if (!refusal.empty()) return refusal;
  }

  const auto fullscreen = [&](std::string_view shaderId, std::string_view debugName, bool resolve,
                              std::span<const rhi::SpecializationConstant> spec = {}) -> std::unique_ptr<rhi::Pipeline> {
    (void)debugName;
    const auto* artifact = shaders_.findArtifact(shaderId);
    if (!artifact) return {};
    const auto vertex = readShaderWords(artifact->vertexSpirv);
    const auto frag = readShaderWords(artifact->fragmentSpirv);
    if (vertex.empty() || frag.empty()) return {};
    auto pipeline = device_->createPipeline({
        .vertexShader = {vertex.data(), vertex.size()},
        .fragmentShader = {frag.data(), frag.size()},
        .vertexInputLayout = {sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}},
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = resolve ? sizeof(DeferredFrameConstants) : 0U,
        .sampledTextureBindingCount =
            resolve ? (5U + 2U * (lighting & 1U) + (lighting >> 1U) + (ao != DeferredAoDepth::None ? 1U : 0U)) : 1U,
        .hasCameraUniformBinding = resolve,
        .hasDepthAttachment = !resolve,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .isolatedBindingsOnly = isolated,
        .fragmentSpecializationConstants = spec,
        .debugName = ATL_DEBUG_NAME(debugName),
    });
    return pipeline.isOk() ? std::move(pipeline.value()) : nullptr;
  };

  const auto resolveKey = lighting | (ao != DeferredAoDepth::None ? 4U : 0U);
  const auto resolveName = "deferred_resolve_" + std::to_string(resolveKey);
  target.resolve = fullscreen("deferred/resolve_" + std::to_string(resolveKey), resolveName, true);
  if (!target.resolve) return ao == DeferredAoDepth::None ? "variant-resolve" : "ao-variant";
  if (blend) {
    // Spec 0197 / ADR 0238 D1: reuse temporal_antialiasing/composite with kExactTexelLoad = true (SpecId 0).
    const std::array<rhi::SpecializationConstant, 1> exactLoadSpec = {
        rhi::SpecializationConstant{.constantId = 0, .value = 1U}};
    target.copy = fullscreen("temporal_antialiasing/composite", "deferred_copy", false, exactLoadSpec);
    if (!target.copy) return "variant-copy";
  }
  return "";
}

rhi::Pipeline* SceneRenderPipeline::resolveDeferredMotionPipeline(DeferredMotionResources& motion,
                                                                  const DrawItem& item) {
  if (!motion.ready() || item.mesh == nullptr || item.material == nullptr) return nullptr;
  if (!motion.shadersLoaded) {
    motion.shadersLoaded = true;
    const auto* rigidArt = shaders_.findArtifact("deferred/motion_vectors_rigid");
    const auto* maskArt = shaders_.findArtifact("deferred/motion_vectors_rigid_mask");
    const auto* skinArt = shaders_.findArtifact("deferred/motion_vectors_skinned");
    if (!rigidArt || !maskArt || !skinArt) return nullptr;
    motion.rigidVertSpirv = readShaderWords(rigidArt->vertexSpirv);
    motion.rigidFragSpirv = readShaderWords(rigidArt->fragmentSpirv);
    motion.maskFragSpirv = readShaderWords(maskArt->fragmentSpirv);
    motion.skinnedVertSpirv = readShaderWords(skinArt->vertexSpirv);
  }
  const bool skinned = item.skinBuffer != nullptr;
  const auto& vertWords = skinned ? motion.skinnedVertSpirv : motion.rigidVertSpirv;
  if (vertWords.empty() || motion.rigidFragSpirv.empty()) return nullptr;

  const Material& mat = *item.material;
  const std::optional<std::uint32_t> uvOff = item.mesh->uvOffsetBytes();
  const bool alphaMask = mat.alphaMode() == MaterialAlphaMode::Mask && mat.sampledTexture() != nullptr &&
                         mat.sampler() != nullptr && uvOff.has_value() && !motion.maskFragSpirv.empty();
  const auto& fragWords = alphaMask ? motion.maskFragSpirv : motion.rigidFragSpirv;

  std::uint32_t stride = item.mesh->vertexStrideBytes();
  if (stride == 0U) {
    switch (mat.pushConstantLayout()) {
      case MaterialPushConstantLayout::ObjectToWorldOnly:
        stride = mat.isLitTextured()
                     ? shaders_.litTextured.layout.strideBytes
                     : (mat.sampledTexture() ? shaders_.unlitTextured.layout.strideBytes
                                             : shaders_.minimalMesh.layout.strideBytes);
        break;
      case MaterialPushConstantLayout::PbrDirectLit:
        stride = mat.normalMapTexture()
                     ? shaders_.pbrIblNormalMap.layout.strideBytes
                     : (shaders_.pbrIbl.layout.strideBytes ? shaders_.pbrIbl.layout.strideBytes
                                                           : shaders_.pbrDirectLit.layout.strideBytes);
        break;
      case MaterialPushConstantLayout::PbrClearcoat:
        stride = mat.normalMapTexture() ? shaders_.pbrClearcoatIblNormalMap.layout.strideBytes
                                        : shaders_.pbrClearcoatIbl.layout.strideBytes;
        break;
      case MaterialPushConstantLayout::PbrSheen:
        stride = mat.normalMapTexture() ? shaders_.pbrSheenIblNormalMap.layout.strideBytes
                                        : shaders_.pbrSheenIbl.layout.strideBytes;
        break;
      case MaterialPushConstantLayout::PbrAnisotropic:
        stride = mat.normalMapTexture() ? shaders_.pbrAnisotropicIblNormalMap.layout.strideBytes
                                        : shaders_.pbrAnisotropicIbl.layout.strideBytes;
        break;
      case MaterialPushConstantLayout::PbrTerrainSplat:
        stride = shaders_.pbrTerrainSplatIbl.layout.strideBytes;
        break;
      case MaterialPushConstantLayout::PbrTerrainSplatArray:
        stride = shaders_.pbrTerrainSplatArrayIbl.layout.strideBytes;
        break;
    }
  }
  if (stride < 3U * sizeof(float)) return nullptr;
  const std::uint32_t uvOffset = uvOff.value_or(0U);

  const MotionPipelineKey key{
      .strideBytes = stride,
      .uvOffsetBytes = uvOffset,
      .skinned = skinned,
      .alphaMask = alphaMask,
      .texture = alphaMask ? mat.sampledTexture() : nullptr,
      .sampler = alphaMask ? mat.sampler() : nullptr,
      .cullMode = rhi::CullMode::None,
  };
  auto [it, inserted] = motion.pipelines.try_emplace(key);
  if (inserted) {
    rhi::VertexInputLayout layout{
        .strideBytes = stride,
        .attributes =
            {
                {.location = 0, .offsetBytes = 0, .format = rhi::VertexAttributeFormat::Float3},
                {.location = 1, .offsetBytes = uvOffset, .format = rhi::VertexAttributeFormat::Float2},
            },
    };
    if (skinned) {
      layout.secondaryVertexStrideBytes = 24U;
      layout.secondaryVertexAttributes = {
          {.location = 9, .offsetBytes = 0, .format = rhi::VertexAttributeFormat::Uint16x4},
          {.location = 10, .offsetBytes = 8, .format = rhi::VertexAttributeFormat::Float4},
      };
    }
    auto created = device_->createPipeline({
        .vertexShader = {vertWords.data(), vertWords.size()},
        .fragmentShader = {fragWords.data(), fragWords.size()},
        .vertexInputLayout = layout,
        .colorFormat = rhi::HdrFormat::Rg16Float,
        .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = sizeof(MotionDrawPushConstants),
        .sampledTextureBindingCount = alphaMask ? 1U : 0U,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = true,
        .depthWriteEnabled = false,
        .depthTestEnabled = true,
        .depthCompareOp = rhi::DepthCompareOp::LessOrEqual,
        .colorBlendMode = rhi::ColorBlendMode::Disabled,
        .cullMode = rhi::CullMode::None,
        .hasVertexStorageBuffer = skinned,
        .debugName = ATL_DEBUG_NAME(skinned ? (alphaMask ? "deferred_motion_skinned_mask" : "deferred_motion_skinned")
                                            : (alphaMask ? "deferred_motion_rigid_mask" : "deferred_motion_rigid")),
    });
    if (created.isOk()) it->second = std::move(created.value());
  }
  return it->second.get();
}

bool SceneRenderPipeline::restoreForwardMaterials(SceneRenderView& view) {
  if (view.deferredLiveMaterials.empty()) return true;
  for (auto* material : view.deferredLiveMaterials) material->replacePipeline({}, false);
  for (auto* material : view.deferredLiveMaterials) {
    std::uint32_t unused = 0;
    auto pipeline = buildMaterialVariantPipeline(*material, MaterialVariantRequest{}, unused);
    if (!pipeline) {
      ATLANTIS_LOG_ERROR("Cannot restore the Forward material pipeline table");
      return false;
    }
    material->replacePipeline(std::move(pipeline), false);
  }
  view.deferredLiveMaterials.clear();
  return true;
}

std::uint64_t SceneRenderPipeline::prepareDeferredGi(DeferredGiResources& target, rhi::Extent2D extent,
                                                     std::uint64_t room, bool ao, bool isolated) {
  const auto fullscreen = [&](std::string_view shaderId, std::string_view name,
                              std::uint32_t bindings) -> std::unique_ptr<rhi::Pipeline> {
    (void)name;
    const auto* artifact = shaders_.findArtifact(shaderId);
    if (!artifact) return {};
    const auto vertex = readShaderWords(artifact->vertexSpirv);
    const auto fragment = readShaderWords(artifact->fragmentSpirv);
    if (vertex.empty() || fragment.empty()) return {};
    auto pipeline = device_->createPipeline({
        .vertexShader = {vertex.data(), vertex.size()},
        .fragmentShader = {fragment.data(), fragment.size()},
        .vertexInputLayout = {sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}},
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = sizeof(DeferredDiffuseGiConstants),
        .sampledTextureBindingCount = bindings,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .isolatedBindingsOnly = isolated,
        .debugName = ATL_DEBUG_NAME(name),
    });
    return pipeline.isOk() ? std::move(pipeline.value()) : nullptr;
  };
  target.tracePipeline = fullscreen("deferred/ssgi_trace", "deferred_ssgi_trace", 6);
  target.compositionPipeline =
      fullscreen(ao ? "deferred/ssgi_compose_ao" : "deferred/ssgi_compose",
                 ao ? "deferred_ssgi_compose_ao" : "deferred_ssgi_compose", ao ? 8 : 7);
  auto linearSampler =
      device_->createSampler({.filter = rhi::Filter::Linear, .debugName = ATL_DEBUG_NAME("deferred_ssgi_linear")});
  if (!target.tracePipeline || !target.compositionPipeline || linearSampler.isErr()) {
    target = {};
    target.refusal = "ssgi-pipeline";
    return 0;
  }
  target.linearSampler = std::move(linearSampler.value());
  rhi::AllocationLimit budget{std::min(kDeferredGiBudget, room)};
  const auto create = [&](std::unique_ptr<rhi::HdrColorTarget>& owner, rhi::Extent2D size,
                          std::string_view name) -> std::string_view {
    (void)name;
    auto result =
        device_->createHdrColorTarget({.extent = size, .debugName = ATL_DEBUG_NAME(name), .allocation = &budget});
    if (result.isErr()) {
      return result.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "ssgi-budget" : "ssgi-allocation";
    }
    budget.maxBytes -= budget.committedBytes;
    target.bytes += budget.committedBytes;
    owner = std::move(result.value());
    return {};
  };
  const rhi::Extent2D halfExtent{(extent.width + 1U) / 2U, (extent.height + 1U) / 2U};
  auto refused = create(target.trace[0], halfExtent, "deferred_ssgi_half_radiance_0");
  if (refused.empty() && !isolated) {
    refused = create(target.trace[1], halfExtent, "deferred_ssgi_half_radiance_1");
  }
  if (refused.empty()) refused = create(target.composition, extent, "deferred_ssgi_composition");
  const auto peak = target.bytes;
  if (!refused.empty()) {
    target = {};
    target.refusal = refused;
  }
  return peak;
}

bool SceneRenderPipeline::prepareDeferredLive(SceneRenderView& view, const ViewEffectsSettings& effects,
                                              rhi::Extent2D extent, std::span<const DrawItem> items, unsigned lighting,
                                              bool materialsAdded, bool missingLocalShadow,
                                              const ViewCameraState& camera, std::uint64_t sceneGeneration,
                                              bool& outFatalRestoreFailure,
                                              const SceneSurfaceCacheUpload* diffuseGiSurfaceCache,
                                              bool hasVfxParticles) {
  outFatalRestoreFailure = false;
  auto refusal = deferredRefusal(effects, extent);
  if (refusal.empty() && missingLocalShadow) refusal = "variant-point-shadow";
  if (refusal.empty() && !shaders_.hasDeferredShaders()) refusal = "platform";
  bool blend = hasVfxParticles;
  bool missingMaterial = false;
  for (const auto& item : items) {
    if (isTransparentAlphaMode(item.material->alphaMode())) {
      blend = true;
    } else if (!item.material->deferredPipeline()) {
      missingMaterial = true;
    }
  }
  DeferredAoDepth ao = DeferredAoDepth::None;
  if (refusal.empty() && effects.ambientOcclusion && (lighting & 1U)) {
    classifyDeferredAo(view.deferredAoDraws, items, camera, (lighting & 2U) != 0,
                       effects.temporalAntialiasing ? extent : rhi::Extent2D{});
    ao = view.deferredAoDraws.depthMode;
  }
  const bool wantsDof = effects.depthOfField.active;
  const GiQualityProfile giProfile = giQualityProfile(effects.giQualityTier);
  const bool wantsProbeHybrid = effects.diffuseGiMode == DiffuseGiMode::ProbeHybrid;
  const bool wantsProbeSurfel = effects.diffuseGiMode == DiffuseGiMode::ProbeSurfel;
  const bool wantsProbeGi = effects.diffuseGiMode == DiffuseGiMode::ProbeWorld || wantsProbeHybrid || wantsProbeSurfel;
  const bool wantsSpecularGi = effects.specularGiMode == SpecularGiMode::Hybrid;
  const bool wantsGi = (effects.screenSpaceDiffuseGi && !wantsProbeGi) || wantsProbeGi;
  const bool hasSurfaceCache = wantsProbeGi && diffuseGiSurfaceCache != nullptr && !diffuseGiSurfaceCache->bomWords.empty();
  const bool hasFarCascade = hasSurfaceCache && giProfile.farCascadeEnabled &&
                             diffuseGiSurfaceCache->farCascade != nullptr &&
                             !diffuseGiSurfaceCache->farCascade->bomWords.empty();
  const std::uint32_t giRomaKey =
      hasSurfaceCache ? (diffuseGiSurfaceCache->config.romaResolution |
                         (hasFarCascade ? (diffuseGiSurfaceCache->farCascade->config.romaResolution << 16U) : 0U))
                      : 0U;
  const std::uint32_t giFarFieldSlots =
      (hasSurfaceCache && diffuseGiSurfaceCache->farField != nullptr)
          ? diffuseGiSurfaceCache->farField->packedSlotCount()
          : 0U;
  const DeferredKey key{extent,
                        sceneGeneration,
                        blend,
                        lighting,
                        effects.ambientOcclusion,
                        ao,
                        effects.temporalAntialiasing,
                        wantsDof,
                        wantsGi,
                        effects.diffuseGiMode,
                        effects.specularGiMode,
                        effects.giQualityTier,
                        hasSurfaceCache,
                        giRomaKey,
                        giFarFieldSlots,
                        refusal};
  const bool stateChanged = view.deferredKey != key;
  if (!stateChanged && !materialsAdded && (view.deferredLive.resolve ? !missingMaterial : true)) {
    return view.deferredLive.resolve != nullptr;
  }

  view.deferredKey = key;
  if (view.planarResources.allocationBytes() != 0 || view.planarResources.receiverPipeline) {
    view.planarResources = {};
  }
  const auto oldBytes = view.deferredLiveBytes;
  const bool wasDeferred = view.deferredLive.resolve != nullptr;
  auto retainedDepthBytes =
      effects.temporalAntialiasing || wantsDof || wantsGi || wantsSpecularGi
          ? (view.depthTexture && view.depthTexture->isSampleable()
                 ? std::max({view.ordinaryDepthBytes, view.deferredLive.depthBytes, view.deferredFallbackDepthBytes})
                 : view.ordinaryDepthBytes)
          : 0;
  view.liveAoDisposition = {};
  view.liveTemporalDisposition = {};
  view.liveDofDisposition = {};
  view.liveGiDisposition = {};
  view.deferredLive.retire();
  view.deferredBlendGiPipelines.clear();
  view.deferredBlendGiDraws.clear();
  view.deferredLiveBytes = 0;
  if (wasDeferred && view.depthTexture && view.depthTexture->isSampleable() &&
      !((wantsDof || wantsGi || wantsSpecularGi) && refusal.empty())) {
    rhi::AllocationLimit receipt{kDeferredPeakBudget - oldBytes};
    auto ordinary = device_->createTexture(
        {.extent = extent, .debugName = ATL_DEBUG_NAME("depth"), .allocation = &receipt});
    if (ordinary.isOk()) {
      view.ordinaryDepthBytes = receipt.committedBytes;
      view.depthTexture = std::move(ordinary.value());
      view.deferredFallbackDepthBytes = 0;
      if (effects.temporalAntialiasing || wantsDof || wantsGi || wantsSpecularGi) {
        retainedDepthBytes = view.ordinaryDepthBytes;
      }
    } else {
      refusal = "allocation-depth-restore";
    }
  }
  if (!restoreForwardMaterials(view)) {
    outFatalRestoreFailure = true;
    return false;
  }
  if (wasDeferred || refusal.empty()) {
    view.temporal = {};
    view.diffuseGi = {};
    view.diffuseGiDraws.clear();
  }
  if (wasDeferred || wantsDof) view.depthOfField = {};
  if (refusal.empty()) {
    if (effects.ambientOcclusion || effects.temporalAntialiasing || wantsDof || wantsGi || wantsSpecularGi) {
      view.ambientOcclusion.retire();
    }
    DeferredTargets candidate;
    const auto candidateRoom = kDeferredPeakBudget - std::min(retainedDepthBytes, kDeferredPeakBudget);
    const bool wantsMotion = effects.temporalAntialiasing || ao != DeferredAoDepth::None || wantsSpecularGi ||
                             wantsProbeSurfel;
    refusal = buildDeferredTargets(candidate, extent, blend, lighting, candidateRoom, false, ao,
                                   view.ordinaryDepthBytes, wantsMotion);
    TemporalResources candidateTemporal;
    if (refusal.empty() && effects.temporalAntialiasing) {
      const auto room = std::min(kDeferredTemporalBudget, candidateRoom - candidate.imageBytes);
      rhi::AllocationLimit budget{room};
      if (!prepareTemporalResources(candidateTemporal, candidate.depth, extent, false, &budget)) {
        refusal = candidateTemporal.refusal;
      }
      ATLANTIS_LOG_INFO("Deferred TAA preparation history_peak_bytes={} reason={}", room - budget.maxBytes,
                        refusal.empty() ? "ready" : refusal);
    }
    DepthOfFieldResources candidateDof;
    const auto sharedBytes = candidate.imageBytes + candidateTemporal.historyBytes;
    auto preparationPeak = std::max(oldBytes, sharedBytes + retainedDepthBytes);
    if (refusal.empty() && wantsDof) {
      view.depthTexture.reset();
      view.deferredFallbackDepthBytes = 0;
      const auto room = std::min(kDeferredDofBudget, kDeferredPeakBudget - sharedBytes);
      rhi::AllocationLimit budget{room};
      if (!prepareDepthOfField(candidateDof, candidate.depth, extent, effects.depthOfField, camera, items, true, false,
                               &budget)) {
        refusal = candidateDof.refusal;
      }
      preparationPeak = std::max(preparationPeak, sharedBytes + room - budget.maxBytes);
      ATLANTIS_LOG_INFO("Deferred DoF preparation dof_bytes={} peak_bytes={} reason={}", room - budget.maxBytes,
                        preparationPeak, refusal.empty() ? "ready" : refusal);
    }
    if (refusal.empty() && wantsProbeGi) {
      view.depthTexture.reset();
      view.deferredFallbackDepthBytes = 0;
      const auto room = sharedBytes < kDeferredExtendedPeakBudget ? (kDeferredExtendedPeakBudget - sharedBytes) : 0ULL;
      const WorldProbeGridConfig cfg = hasSurfaceCache ? diffuseGiSurfaceCache->config : WorldProbeGridConfig{};
      const WorldProbeGridConfig* farCfg = hasFarCascade ? &diffuseGiSurfaceCache->farCascade->config : nullptr;
      const std::uint32_t maxSurfels = giProfile.surfelMaxCount > 0U ? giProfile.surfelMaxCount : kSurfelMaxCount;
      const std::uint32_t maxTileEntries =
          giProfile.surfelMaxTileEntries > 0U ? giProfile.surfelMaxTileEntries : kSurfelMaxTileEntries;
      if (candidate.probeWorld.prepare(*device_, shaders_, extent, cfg, lighting, ao != DeferredAoDepth::None, room,
                                       wantsProbeHybrid, false, farCfg, wantsProbeSurfel, maxSurfels,
                                       maxTileEntries, false, giFarFieldSlots)) {
        candidate.probeWorld.staggeredStride = giProfile.nearProbeStride;
        candidate.probeWorld.farStaggeredStride = giProfile.farProbeStride;
        candidate.probeWorld.surfelMaxUpdates =
            giProfile.surfelMaxUpdates > 0U ? giProfile.surfelMaxUpdates : kSurfelDefaultUpdates;
        candidate.probeWorld.surfelWarmupUpdates =
            giProfile.surfelWarmupUpdates > 0U ? giProfile.surfelWarmupUpdates : kSurfelWarmupUpdates;
        candidate.probeWorld.surfelCosineSupplement =
            giProfile.surfelCosineSupplement || effects.giQualityTier == GiQualityTier::High;
        preparationPeak = std::max(preparationPeak, sharedBytes + candidate.probeWorld.bytes);
      }
      ATLANTIS_LOG_INFO(
          "Deferred {} GI preparation gi_bytes={} peak_bytes={} surface_cache={} far_cascade={} far_field_slots={} surfels={} reason={}",
          wantsProbeSurfel ? "ProbeSurfel" : (wantsProbeHybrid ? "ProbeHybrid" : "ProbeWorld"),
          candidate.probeWorld.bytes, preparationPeak, hasSurfaceCache ? "on" : "off", hasFarCascade ? "on" : "off",
          giFarFieldSlots, wantsProbeSurfel ? candidate.probeWorld.surfelMaxCount : 0U,
          candidate.probeWorld.refusal.empty() ? "ready" : candidate.probeWorld.refusal);
    } else if (refusal.empty() && wantsGi) {
      if (supportsDeferredGi(items)) {
        view.depthTexture.reset();
        view.deferredFallbackDepthBytes = 0;
        const auto giPeak = prepareDeferredGi(candidate.gi, extent, kDeferredExtendedPeakBudget - sharedBytes,
                                              ao != DeferredAoDepth::None, false);
        preparationPeak = std::max(preparationPeak, sharedBytes + giPeak);
        ATLANTIS_LOG_INFO("Deferred SSGI preparation gi_bytes={} peak_bytes={} reason={}", candidate.gi.bytes,
                          preparationPeak, candidate.gi.refusal.empty() ? "ready" : candidate.gi.refusal);
      } else {
        candidate.gi.refusal = "ssgi-no-receiver";
      }
    }
    if (refusal.empty() && wantsSpecularGi) {
      view.depthTexture.reset();
      view.deferredFallbackDepthBytes = 0;
      const auto usedBytes = sharedBytes + candidateDof.colorBytes + candidate.gi.bytes + candidate.probeWorld.bytes;
      const auto specCap = kDeferredExtendedPeakBudget + kDeferredSpecularGiBudget;
      const auto room = usedBytes < specCap ? std::min(kDeferredSpecularGiBudget, specCap - usedBytes) : 0ULL;
      if (candidate.specularGi.prepare(*device_, shaders_, extent, room, false, giProfile.specularResolutionDivisor)) {
        candidate.specularGi.maxSsrSteps = giProfile.specularMaxSsrSteps;
        candidate.specularGi.maxRoughness = giProfile.specularMaxRoughness;
        candidate.specularGi.twoPassFilter = giProfile.specularTwoPassFilter;
        preparationPeak = std::max(preparationPeak, usedBytes + candidate.specularGi.bytes);
      }
      ATLANTIS_LOG_INFO("Deferred SpecularGI preparation spec_bytes={} peak_bytes={} div={} passes={} reason={}",
                        candidate.specularGi.bytes, preparationPeak, candidate.specularGi.resolutionDivisor,
                        candidate.specularGi.twoPassFilter ? 2U : 1U,
                        candidate.specularGi.refusal.empty() ? "ready" : candidate.specularGi.refusal);
    }
    if (refusal.empty()) {
      const bool pointReceiver = (lighting & 2U) != 0;
      std::unordered_set<const Material*> distinct;
      std::unordered_map<std::string, std::vector<std::uint32_t>> fragments;
      std::vector<Material*> materials;
      std::vector<const std::vector<std::uint32_t>*> recipes;
      for (const auto& item : items) {
        const auto* material = item.material;
        if (isTransparentAlphaMode(material->alphaMode()) || !distinct.insert(material).second) continue;
        const auto logicalId = deferredMaterialShader(*material, pointReceiver);
        auto [shader, added] = fragments.try_emplace(logicalId);
        if (added) {
          if (const auto* artifact = shaders_.findArtifact(logicalId)) {
            shader->second = readShaderWords(artifact->fragmentSpirv);
          }
        }
        if (shader->second.empty()) {
          refusal = "variant-material";
          break;
        }
        materials.push_back(const_cast<Material*>(material));
        recipes.push_back(&shader->second);
      }
      if (refusal.empty()) {
        for (auto* material : materials) material->replacePipeline({}, false);
        view.deferredLiveMaterials = std::move(materials);
        for (std::size_t index = 0; index < recipes.size(); ++index) {
          auto* material = view.deferredLiveMaterials[index];
          std::uint32_t unused = 0;
          MaterialVariantRequest variantReq{};
          variantReq.deferred = true;
          variantReq.deferredPointReceiver = pointReceiver;
          variantReq.preparedDeferredFragment = recipes[index];
          auto pipeline = buildMaterialVariantPipeline(*material, variantReq, unused);
          if (!pipeline) {
            refusal = "variant-material";
            break;
          }
          material->replacePipeline(std::move(pipeline), true);
        }
        if (!refusal.empty() && !restoreForwardMaterials(view)) {
          outFatalRestoreFailure = true;
          return false;
        }
      }
      if (refusal.empty()) {
        const auto grossBytes = sharedBytes + candidateDof.colorBytes + candidate.gi.bytes +
                                candidate.probeWorld.bytes + candidate.specularGi.bytes;
        view.deferredLiveBytes = grossBytes - std::min(view.ordinaryDepthBytes, candidate.depthBytes);
        ATLANTIS_LOG_INFO(
            "Deferred live allocations gross_bytes={} peak_bytes={} ordinary_depth_bytes={} sampled_depth_bytes={} "
            "opaque_sets={}",
            grossBytes, preparationPeak, view.ordinaryDepthBytes, candidate.depthBytes,
            view.deferredLiveMaterials.size());
        view.depthTexture = std::move(candidate.depth);
        view.deferredFallbackDepthBytes = 0;
        view.deferredLive = std::move(candidate);
        if (effects.temporalAntialiasing) view.temporal = std::move(candidateTemporal);
        if (wantsDof) view.depthOfField = std::move(candidateDof);
      }
    }
    if (!refusal.empty() && !view.depthTexture) {
      view.deferredFallbackDepthBytes = candidate.depthBytes;
      view.depthTexture = std::move(candidate.depth);
    }
    if (!refusal.empty() && effects.ambientOcclusion) {
      ATLANTIS_LOG_INFO("Deferred AO candidate declined reason={} peak_bytes={} ao_bytes={}", refusal,
                        std::max(oldBytes, candidate.imageBytes), candidate.ao.allocationBytes);
    }
  }
  reportRenderPath("live", extent, RenderPath::Deferred, view.deferredLive.resolve != nullptr,
                   refusal.empty() ? "admitted" : refusal, view.deferredLiveBytes);
  return view.deferredLive.resolve != nullptr;
}

}  // namespace atlantis::renderer
