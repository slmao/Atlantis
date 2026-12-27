#include <atlantis/renderer/scene_render_pipeline.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/temporal_reprojection.h>

#include <algorithm>
#include <cmath>
#include <fstream>
#include <string>

namespace atlantis::renderer {
namespace {

std::optional<std::vector<std::uint32_t>> readSpirvFile(const std::filesystem::path& path) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in) return std::nullopt;
  const auto size = in.tellg();
  if (size <= 0 || size % static_cast<std::streamoff>(sizeof(std::uint32_t)) != 0) return std::nullopt;
  in.seekg(0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(size) / sizeof(std::uint32_t));
  if (!in.read(reinterpret_cast<char*>(words.data()), size)) return std::nullopt;
  return words;
}

std::uint32_t pbrOrLitBaseSampledBindings(const Material& material) noexcept {
  const bool ibl = material.environmentBinding() == MaterialEnvironmentBinding::Ibl;
  const bool normal = material.normalMapTexture() != nullptr;
  if (material.isLitTextured()) return 1U;
  if (normal) return ibl ? 6U : 4U;
  return ibl ? 5U : 3U;
}

bool receivesAmbientOcclusion(const DrawItem& item, bool localShadow) noexcept {
  const auto& material = *item.material;
  if (material.alphaMode() != MaterialAlphaMode::Opaque ||
      material.environmentBinding() != MaterialEnvironmentBinding::Ibl ||
      material.pushConstantLayout() != MaterialPushConstantLayout::PbrDirectLit) {
    return false;
  }
  const bool packed = material.metallicRoughnessMap() != nullptr;
  const bool materialAo = material.occlusionMap() != nullptr;
  if (packed && !materialAo) return false;
  // Forward retains its chosen local shadow when the combined material exceeds its sampler budget.
  return !(localShadow && item.localShadowPipeline && packed && materialAo && material.normalMapTexture());
}

bool mayContributeCameraDepth(const DrawItem& item, const std::array<float, 16>& clip) noexcept {
  const auto& bounds = item.mesh->localBounds();
  return !bounds || overlapsPlanarFrustum(clip, item.objectToWorld, bounds->minimum, bounds->maximum);
}

}  // namespace

void SceneRenderPipeline::reportPlanarPath(std::string_view view, bool deferred, bool active,
                                           const PlanarResources& resources, std::uint64_t occupied) {
  ATLANTIS_LOG_INFO(
      "Planar path view={} route={} effective={} reason={} color_bytes={} depth_bytes={} mirror_camera_bytes={} "
      "receiver_camera_bytes={} peak_bytes={} released_bytes={}",
      view, deferred ? "deferred" : "forward", active ? "on" : "off", resources.disposition, resources.colorBytes,
      resources.depthBytes, resources.cameraBytes, resources.receiverCameraBytes, occupied + resources.preparationPeak,
      resources.preparationPeak - resources.allocationBytes());
}

void SceneRenderPipeline::logLocalShadowFallback(SceneRenderView& view, std::uint64_t sceneGeneration) {
  if (view.localShadowFailureLogged) return;
  ATLANTIS_LOG_WARN(
      "Local point shadow unavailable for scene generation {}. Check atlas device support and shader package.",
      sceneGeneration);
  view.localShadowFailureLogged = true;
}

std::unique_ptr<rhi::ShadowMap> SceneRenderPipeline::createLocalShadowAtlas(std::string_view name) {
  auto atlas = device_->createShadowMap({.extent = kLocalShadowExtent, .debugName = name});
  return atlas.isOk() ? std::move(atlas.value()) : nullptr;
}

bool SceneRenderPipeline::ensureLocalShadowCaster() {
  if (localShadowCaster_) return true;
  const auto* casterArtifact = shaders_.findArtifact("local_shadow/cast");
  if (!casterArtifact) return false;
  const auto vertex = readSpirvFile(casterArtifact->vertexSpirv);
  const auto fragment = readSpirvFile(casterArtifact->fragmentSpirv);
  if (!vertex || !fragment) return false;
  auto pipeline = device_->createPipeline({
      .vertexShader = {vertex->data(), vertex->size()},
      .fragmentShader = {fragment->data(), fragment->size()},
      .vertexInputLayout = shaders_.shadowCast.layout,
      .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = sizeof(float) * 16,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .hasColorAttachment = false,
      .debugName = ATL_DEBUG_NAME("pipeline:local_shadow_cast"),
  });
  if (pipeline.isErr()) return false;
  localShadowCaster_ = std::move(pipeline.value());
  return true;
}

std::pair<std::unique_ptr<rhi::ShadowMap>, std::uint32_t> SceneRenderPipeline::createDirectionalCascadeAtlas(
    std::string_view name) {
#if !defined(__ANDROID__)
  {
    auto atlas = device_->createShadowMap({.extent = {4096, 4096}, .debugName = name});
    if (atlas.isOk()) return {std::move(atlas.value()), 2048U};
  }
#endif
  auto fallback = device_->createShadowMap({.extent = {2048, 2048}, .debugName = name});
  if (fallback.isOk()) return {std::move(fallback.value()), 1024U};
  return {nullptr, 0U};
}

bool SceneRenderPipeline::prepareDirectionalCascadePipelines(MaskShadowCasterCache& cache,
                                                             std::span<const DrawItem> items,
                                                             std::vector<rhi::Pipeline*>& outMaskPipelines) {
  outMaskPipelines.assign(items.size(), nullptr);
  if (!ensureLocalShadowCaster()) return false;

  bool needsMaskShader = false;
  for (const DrawItem& item : items) {
    if (item.material->alphaMode() == MaterialAlphaMode::Mask && item.material->sampledTexture() != nullptr &&
        item.material->sampler() != nullptr) {
      needsMaskShader = true;
      break;
    }
  }
  if (!needsMaskShader) return true;

  if (maskShadowVertexSpirv_.empty() || maskShadowFragmentSpirv_.empty()) {
    const auto* artifact = shaders_.findArtifact("shadow_cast/mask");
    if (!artifact) return true;  // gracefully fall back to opaque casting if mask shader not packaged
    const auto vertex = readSpirvFile(artifact->vertexSpirv);
    const auto fragment = readSpirvFile(artifact->fragmentSpirv);
    if (!vertex || !fragment) return true;
    maskShadowVertexSpirv_ = *vertex;
    maskShadowFragmentSpirv_ = *fragment;
  }

  for (std::size_t i = 0; i < items.size(); ++i) {
    const auto& material = *items[i].material;
    if (material.alphaMode() != MaterialAlphaMode::Mask || !material.sampledTexture() || !material.sampler()) continue;
    const MaskShadowCasterKey key{material.sampledTexture(), material.sampler()};
    auto it = cache.find(key);
    if (it == cache.end()) {
      auto pipeline = device_->createPipeline({
          .vertexShader = {maskShadowVertexSpirv_.data(), maskShadowVertexSpirv_.size()},
          .fragmentShader = {maskShadowFragmentSpirv_.data(), maskShadowFragmentSpirv_.size()},
          .vertexInputLayout = shaders_.unlitTextured.layout,
          .depthFormat = rhi::DepthFormat::D32Sfloat,
          .pushConstantSizeBytes = 80,
          .sampledTextureBindingCount = 1,
          .hasCameraUniformBinding = false,
          .hasDepthAttachment = true,
          .depthWriteEnabled = true,
          .hasColorAttachment = false,
          .cullMode = rhi::CullMode::None,
          .debugName = ATL_DEBUG_NAME("pipeline:shadow_cast_mask"),
      });
      if (pipeline.isErr()) continue;
      it = cache.emplace(key, std::move(pipeline.value())).first;
    }
    outMaskPipelines[i] = it->second.get();
  }
  return true;
}

std::optional<LocalShadowInput> SceneRenderPipeline::localShadowInput(
    const ViewLocalShadowLight& light, rhi::ShadowMap* atlas, std::span<const DrawItem> casters) const {
  if (!atlas || !localShadowCaster_) return std::nullopt;
  return LocalShadowInput{*atlas, *shadowMapSampler_, *localShadowCaster_, light.position, light.range, casters};
}

bool SceneRenderPipeline::prepareLocalShadowPipelines(SceneRenderView& view, std::span<DrawItem> items,
                                                      const ViewLocalShadowLight& light,
                                                      LocalShadowReceivers* isolatedReceivers, bool isolatedCapture) {
  if (!ensureLocalShadowCaster()) return false;

  const auto cacheFor = [&](const DrawItem& item) -> LocalShadowReceivers& {
    return (item.omitEnvironmentSpecular || isolatedCapture) && isolatedReceivers ? *isolatedReceivers
                                                                                  : view.localShadowReceivers;
  };
  for (const DrawItem& item : items) {
    const auto& material = *item.material;
    const bool lit = material.isLitTextured();
    if (!lit && material.pushConstantLayout() != MaterialPushConstantLayout::PbrDirectLit) continue;
    if (!intersectsPointLightRange(item, light.position, light.range)) continue;
    auto& cache = cacheFor(item);
    if (cache.contains(&material)) continue;
    const bool ibl = material.environmentBinding() == MaterialEnvironmentBinding::Ibl;
    const bool normal = material.normalMapTexture() != nullptr;
    const bool packed = material.metallicRoughnessMap() != nullptr;
    const bool occlusion = material.occlusionMap() != nullptr;
    const bool blend = material.alphaMode() == MaterialAlphaMode::Blend;
    const bool additive = material.alphaMode() == MaterialAlphaMode::Additive;
    const bool transparent = blend || additive;
    std::string shader = lit ? "lit_textured" : (ibl ? "pbr_ibl" : "pbr_direct_lit");
    if (normal) shader += "_normal_map";
    if (ibl && occlusion) {
      shader += packed ? "_occlusion_packed" : "_occlusion";
    } else if (packed) {
      shader += "_metallic_roughness";
    }
    const auto atlasBinding = pbrOrLitBaseSampledBindings(material) + (packed ? 1U : 0U) + (occlusion ? 1U : 0U) + 1U;
    const std::string logicalId = "local_shadow/" + shader;
    const auto* artifact = shaders_.findArtifact(logicalId);
    if (!artifact) {
      ATLANTIS_LOG_WARN("Local shadow receiver shader missing: {}", logicalId);
      return false;
    }
    const auto vertex = readSpirvFile(artifact->vertexSpirv);
    const auto fragment = readSpirvFile(artifact->fragmentSpirv);
    if (!vertex || !fragment) {
      ATLANTIS_LOG_WARN("Local shadow receiver shader unreadable: {}", logicalId);
      return false;
    }
    const auto& layout = lit
                             ? shaders_.litTextured.layout
                             : (normal ? (ibl ? shaders_.pbrIblNormalMap.layout : shaders_.pbrDirectLitNormalMap.layout)
                                       : (ibl ? shaders_.pbrIbl.layout : shaders_.pbrDirectLit.layout));
    std::vector<rhi::SpecializationConstant> spec;
    if (item.omitEnvironmentSpecular && ibl && !lit) {
      spec.push_back(rhi::SpecializationConstant{.constantId = 0, .value = 1U});
    }
    if (blend && !lit) {
      spec.push_back(rhi::SpecializationConstant{.constantId = 1, .value = 1U});
    }
    auto pipeline = device_->createPipeline({
        .vertexShader = {vertex->data(), vertex->size()},
        .fragmentShader = {fragment->data(), fragment->size()},
        .vertexInputLayout = layout,
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = lit ? 64U : 128U,
        .sampledTextureBindingCount = atlasBinding,
        .depthWriteEnabled = !transparent,
        .colorBlendMode = blend ? (lit ? rhi::ColorBlendMode::AlphaBlend : rhi::ColorBlendMode::PremultipliedAlpha)
                                : (additive ? rhi::ColorBlendMode::Additive : rhi::ColorBlendMode::Disabled),
        .cullMode = (blend && !lit) ? rhi::CullMode::Back : rhi::CullMode::None,
        .isolatedBindingsOnly = &cache == isolatedReceivers,
        .fragmentSpecializationConstants = spec,
        .debugName = ATL_DEBUG_NAME("pipeline:local_shadow:" + shader),
    });
    if (pipeline.isErr()) {
      ATLANTIS_LOG_WARN("Local shadow receiver pipeline {} failed ({})", shader, static_cast<int>(pipeline.error()));
      return false;
    }
    cache.emplace(&material, LocalShadowReceiver{std::move(pipeline.value()), atlasBinding});
  }
  for (DrawItem& item : items) {
    const auto& cache = cacheFor(item);
    if (const auto found = cache.find(item.material); found != cache.end()) {
      item.localShadowPipeline = found->second.pipeline.get();
      item.localShadowBinding = found->second.binding;
    }
  }
  return true;
}

std::optional<PlanarView> SceneRenderPipeline::preparePlanarReflection(
    PlanarResources& resources, const PlanarSurface& surface, std::span<const DrawItem> items,
    const ViewCameraState& camera, rhi::Extent2D extent, bool isolated, bool capture,
    std::optional<std::uint64_t> allocationRoom,
    const WaterPlanarRequest* waterPlanar, const LodCameraParams* lodCamera) {
  resources.preparationPeak = resources.allocationBytes();
  const bool waterOnly = (waterPlanar != nullptr);
  const auto receiver = waterOnly ? items.end()
                                  : std::ranges::find_if(items, [](const auto& item) { return item.planarReceiver; });
  std::optional<PlanarView> view;
  if (waterOnly) {
    view = makePlanarView(waterPlanar->surface, waterPlanar->surfaceToWorld, camera.view, camera.projection,
                          camera.worldPosition, extent.width, extent.height);
  } else if (receiver != items.end() && !receiver->omitEnvironmentSpecular) {
    view = makePlanarView(surface, receiver->objectToWorld, camera.view, camera.projection, camera.worldPosition,
                          extent.width, extent.height);
  }
  if (!view) {
    const auto releasedBytes = resources.allocationBytes();
    resources = {};
    resources.preparationPeak = releasedBytes;
    resources.disposition = (!waterOnly && receiver == items.end()) ? "receiver-ineligible" : "aperture-ineligible";
    return std::nullopt;
  }

  rhi::Extent2D target{view->extent[0], view->extent[1]};
  const auto room = allocationRoom ? std::min(*allocationRoom, kPlanarContextBudget) : UINT64_MAX;
  // Scale water planar target proportionally on high-DPI/4K displays so it fits inside kPlanarContextBudget (8 MB).
  if (waterOnly && room < UINT64_MAX) {
    constexpr std::uint64_t kHeadroomBytes = 512ULL * 1024ULL;
    constexpr std::uint64_t kBytesPerPixel = 12ULL;  // Rgba16Float (8 B) + D32Sfloat (4 B)
    const std::uint64_t pixelBudget = room > kHeadroomBytes ? (room - kHeadroomBytes) / kBytesPerPixel : 0ULL;
    const std::uint64_t currentPixels = static_cast<std::uint64_t>(target.width) * target.height;
    if (pixelBudget > 0ULL && currentPixels > pixelBudget) {
      const float scale = std::sqrt(static_cast<float>(pixelBudget) / static_cast<float>(currentPixels));
      target.width = std::max<std::uint32_t>(16U, static_cast<std::uint32_t>(target.width * scale) & ~1U);
      target.height = std::max<std::uint32_t>(16U, static_cast<std::uint32_t>(target.height * scale) & ~1U);
      view->extent = {target.width, target.height};
    }
  }
  const Material* receiverMat = waterOnly ? nullptr : receiver->material;
  if (allocationRoom && resources.refusedExtent == target && resources.refusedRoom == room &&
      resources.receiverMaterial == receiverMat) {
    return std::nullopt;
  }
  const auto decline = [&](std::string_view reason) -> std::optional<PlanarView> {
    const auto peak = resources.preparationPeak;
    resources = {};
    resources.disposition = reason;
    resources.preparationPeak = peak;
    resources.refusedExtent = target;
    resources.refusedRoom = room;
    resources.receiverMaterial = receiverMat;
    return std::nullopt;
  };

  if (waterOnly) {
    resources.receiverPipeline.reset();
    resources.receiverMaterial = nullptr;
    resources.binding = 0;
  } else if (!resources.receiverPipeline || resources.receiverMaterial != receiver->material) {
    MaterialVariantRequest receiverReq{};
    receiverReq.planarReceiver = true;
    receiverReq.isolated = isolated;
    resources.receiverPipeline = buildMaterialVariantPipeline(*receiver->material, receiverReq, resources.binding);
    if (!resources.receiverPipeline) return decline("variant-receiver");
    resources.receiverMaterial = receiver->material;
  }

  const bool replaceImages = !resources.color || resources.color->extent() != target;
  if (replaceImages) {
    resources.color.reset();
    resources.depth.reset();
    resources.colorBytes = resources.depthBytes = 0;
  }
  const auto retained = resources.allocationBytes();
  if (allocationRoom && retained > room) return decline("budget");
  rhi::AllocationLimit limit{room - retained};
  const auto charge = [&](std::uint64_t& bytes) {
    bytes = limit.committedBytes;
    limit.maxBytes -= bytes;
    resources.preparationPeak = std::max(resources.preparationPeak, resources.allocationBytes());
  };
  const auto name = isolated || capture ? "planar:capture" : "planar:viewport";
  if (replaceImages) {
    auto color = device_->createHdrColorTarget({.extent = target, .debugName = name, .allocation = &limit});
    if (color.isErr()) {
      return decline(color.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "budget-color"
                                                                                     : "allocation-color");
    }
    charge(resources.colorBytes);
    auto depth = device_->createTexture({.extent = target, .debugName = name, .allocation = &limit});
    if (depth.isErr()) {
      return decline(depth.error() == rhi::TextureCreateError::BudgetExceeded ? "budget-depth" : "allocation-depth");
    }
    charge(resources.depthBytes);
    resources.color = std::move(color.value());
    resources.depth = std::move(depth.value());
  }
  if (!resources.receiverCamera) {
    auto reflected = device_->createBuffer({
        .purpose = rhi::BufferPurpose::Uniform,
        .sizeBytes = shaders_.cameraUniformBufferBytes,
        .debugName = ATL_DEBUG_NAME("planar_mirror_camera"),
        .allocation = &limit,
    });
    if (reflected.isErr()) {
      return decline(reflected.error() == rhi::BufferCreateError::BudgetExceeded ? "budget-mirror-camera"
                                                                                 : "allocation-mirror-camera");
    }
    charge(resources.cameraBytes);
    auto receiverBuffer = device_->createBuffer({
        .purpose = rhi::BufferPurpose::Uniform,
        .sizeBytes = shaders_.cameraUniformBufferBytes + sizeof(view->screenToUv),
        .debugName = ATL_DEBUG_NAME("planar_receiver_camera"),
        .allocation = &limit,
    });
    if (receiverBuffer.isErr()) {
      return decline(receiverBuffer.error() == rhi::BufferCreateError::BudgetExceeded ? "budget-receiver-camera"
                                                                                      : "allocation-receiver-camera");
    }
    charge(resources.receiverCameraBytes);
    auto sampler = device_->createSampler({.filter = rhi::Filter::Linear});
    if (sampler.isErr()) return decline("allocation-sampler");
    resources.reflectedCamera = std::move(reflected.value());
    resources.receiverCamera = std::move(receiverBuffer.value());
    resources.sampler = std::move(sampler.value());
  }
  resources.reflectedItems.clear();
  struct WaterPlanarCandidate {
    const DrawItem* item = nullptr;
    const Mesh* drawMesh = nullptr;
    float priority = 0.0f;
  };
  std::vector<WaterPlanarCandidate> waterCandidates;
  if (waterOnly) waterCandidates.reserve(items.size());

  for (const auto& item : items) {
    if (isTransparentAlphaMode(item.material->alphaMode())) continue;
    // Static planar producer pipelines use non-skinned vertex layouts; skip skinned meshes safely.
    if (item.skinBuffer != nullptr) continue;
    const Mesh* drawMesh = item.mesh;
    if (waterOnly && item.lodGroup != nullptr && lodCamera != nullptr) {
      // Reuse shadow-bias LOD selection in half-res reflections without mutating primary hysteresis.
      const LodSelectionResult sel =
          selectMeshLod(*item.lodGroup, item.mesh->localBounds(), item.objectToWorld, *lodCamera, nullptr, true);
      if (sel.culled || sel.mesh == nullptr) continue;
      drawMesh = sel.mesh;
    }
    float visualPriority = 1.0f;
    if (const auto& bounds = drawMesh->localBounds()) {
      const auto& m = item.objectToWorld;
      const float yMax =
          m[13] +
          std::max(m[1] * bounds->minimum[0], m[1] * bounds->maximum[0]) +
          std::max(m[5] * bounds->minimum[1], m[5] * bounds->maximum[1]) +
          std::max(m[9] * bounds->minimum[2], m[9] * bounds->maximum[2]);
      if (waterOnly) {
        // CPU cull meshes lying entirely below the water plane before oblique GPU clipping.
        if (yMax <= waterPlanar->waterLevelY - 0.05f) continue;
      }
      if (!overlapsPlanarFrustum(view->worldToClip, item.objectToWorld, bounds->minimum, bounds->maximum)) {
        continue;
      }
      if (waterOnly) {
        const float dx = bounds->maximum[0] - bounds->minimum[0];
        const float dy = bounds->maximum[1] - bounds->minimum[1];
        const float dz = bounds->maximum[2] - bounds->minimum[2];
        const float sx = std::sqrt(m[0] * m[0] + m[1] * m[1] + m[2] * m[2]);
        const float sy = std::sqrt(m[4] * m[4] + m[5] * m[5] + m[6] * m[6]);
        const float sz = std::sqrt(m[8] * m[8] + m[9] * m[9] + m[10] * m[10]);
        const float aboveWater = std::max(0.1f, yMax - waterPlanar->waterLevelY);
        const float horizSpan = std::max(dx * sx, dz * sz);
        visualPriority = aboveWater * std::max(horizSpan, dy * sy);
        if (item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplat ||
            item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplatArray) {
          visualPriority += 1.0e6f;
        }
      }
    }
    if (waterOnly) {
      waterCandidates.push_back({&item, drawMesh, visualPriority});
      continue;
    }
    auto& pipeline = resources.producerPipelines[item.material];
    if (!pipeline) {
      std::uint32_t unused = 0;
      MaterialVariantRequest producerReq{};
      producerReq.planarReceiver = false;
      producerReq.isolated = isolated;
      pipeline = buildMaterialVariantPipeline(*item.material, producerReq, unused);
      if (!pipeline) return decline("variant-producer");
    }
    auto& reflected = resources.reflectedItems.emplace_back(item);
    reflected.mesh = drawMesh;
    reflected.planarProducerPipeline = pipeline.get();
  }
  if (waterOnly) {
    // Bound planar producer descriptor sets below VulkanDevice's global ceiling while keeping large structures first.
    constexpr std::size_t kMaxWaterPlanarProducers = 72u;
    std::stable_sort(waterCandidates.begin(), waterCandidates.end(),
                     [](const WaterPlanarCandidate& a, const WaterPlanarCandidate& b) {
                       return a.priority > b.priority;
                     });
    for (const WaterPlanarCandidate& c : waterCandidates) {
      rhi::Pipeline* rawPipeline = nullptr;
      if (const auto it = resources.producerPipelines.find(c.item->material);
          it != resources.producerPipelines.end()) {
        rawPipeline = it->second.get();
      } else if (resources.producerPipelines.size() < kMaxWaterPlanarProducers) {
        std::uint32_t unused = 0;
        MaterialVariantRequest producerReq{};
        producerReq.planarReceiver = false;
        producerReq.isolated = isolated;
        if (auto built = buildMaterialVariantPipeline(*c.item->material, producerReq, unused)) {
          rawPipeline = built.get();
          resources.producerPipelines.emplace(c.item->material, std::move(built));
        }
      }
      if (rawPipeline == nullptr) continue;
      auto& reflected = resources.reflectedItems.emplace_back(*c.item);
      reflected.mesh = c.drawMesh;
      reflected.planarProducerPipeline = rawPipeline;
    }
  }
  resources.refusedExtent = {};
  resources.disposition = "active";
  return view;
}

PlanarReflectionInput SceneRenderPipeline::buildPlanarReflectionInput(PlanarResources& resources) noexcept {
  return {*resources.color, *resources.depth, *resources.reflectedCamera, *resources.receiverCamera,
          resources.receiverPipeline.get(), *resources.sampler, resources.binding, resources.reflectedItems};
}

std::optional<DepthOfFieldInput> SceneRenderPipeline::prepareDepthOfField(
    DepthOfFieldResources& resources, std::unique_ptr<rhi::Texture>& depth, rhi::Extent2D extent,
    const ViewDepthOfFieldSettings& lens, const ViewCameraState& camera, std::span<const DrawItem> items,
    bool existingBlendTarget, bool retainPreparedTargets, rhi::AllocationLimit* allocation,
    bool hasVfxParticles) {
  if (resources.extent != extent) {
    resources = {};
    resources.extent = extent;
  }
  if (resources.unavailable) return std::nullopt;
  const auto fallback = [&](std::string_view refusal) -> std::optional<DepthOfFieldInput> {
    if (!retainPreparedTargets) {
      resources = {};
      resources.extent = extent;
    }
    resources.unavailable = true;
    resources.refusal = refusal;
    ATLANTIS_LOG_WARN("Depth of field unavailable for {}x{}: {}", extent.width, extent.height, refusal);
    return std::nullopt;
  };
  const auto charge = [&] {
    if (!allocation) return std::uint64_t{0};
    allocation->maxBytes -= allocation->committedBytes;
    return allocation->committedBytes;
  };
  if (!depthOfFieldGather_) {
    depthOfFieldGather_ = createFullscreenHdrPipeline("depth_of_field", "depth_of_field", 2,
                                                      sizeof(DepthOfFieldConstants), false);
    if (!depthOfFieldGather_) return fallback("dof-pipeline");
  }
  const bool needsBlendTarget =
      !existingBlendTarget &&
      (hasVfxParticles || std::ranges::any_of(items, [](const auto& item) {
         return isTransparentAlphaMode(item.material->alphaMode());
       }));
  if (needsBlendTarget && !temporalComposite_) {
    temporalComposite_ =
        createFullscreenHdrPipeline("temporal_antialiasing/composite", "taa_composite", 1, 0, true);
    if (!temporalComposite_) return fallback("dof-copy-pipeline");
  }
  if (!resources.color) {
    auto result = device_->createHdrColorTarget(
        {.extent = extent, .debugName = ATL_DEBUG_NAME("dof_hdr"), .allocation = allocation});
    if (result.isErr()) {
      return fallback(result.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "dof-budget" : "dof-hdr");
    }
    resources.colorBytes = charge();
    resources.color = std::move(result.value());
  }
  if (!needsBlendTarget) {
    if (!retainPreparedTargets) {
      resources.continuation.reset();
      resources.continuationBytes = 0;
    }
  } else if (!resources.continuation) {
    auto result = device_->createHdrColorTarget(
        {.extent = extent, .debugName = ATL_DEBUG_NAME("dof_composition"), .allocation = allocation});
    if (result.isErr()) {
      return fallback(result.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "dof-budget"
                                                                                       : "dof-composition");
    }
    resources.continuationBytes = charge();
    resources.continuation = std::move(result.value());
  }
  if (!depth || !depth->isSampleable()) {
    auto sampled = device_->createTexture(
        {.extent = extent, .sampled = true, .debugName = ATL_DEBUG_NAME("dof_depth"), .allocation = allocation});
    if (sampled.isErr()) {
      return fallback(sampled.error() == rhi::TextureCreateError::BudgetExceeded ? "dof-budget" : "dof-depth");
    }
    resources.depthBytes = charge();
    depth = std::move(sampled.value());
  }
  return DepthOfFieldInput{
      *resources.color,
      *depthOfFieldGather_,
      *shadowMapSampler_,
      {{1.0f / static_cast<float>(extent.width), 1.0f / static_cast<float>(extent.height)},
       {camera.projection[10], camera.projection[14]},
       1.0f / lens.focusDistance,
       1.0f / lens.farTransition,
       lens.farBlurRadius},
      needsBlendTarget ? resources.continuation.get() : nullptr,
      needsBlendTarget ? temporalComposite_.get() : nullptr,
  };
}

bool SceneRenderPipeline::prepareTemporalResources(TemporalResources& resources, std::unique_ptr<rhi::Texture>& depth,
                                                   rhi::Extent2D extent, bool blend,
                                                   rhi::AllocationLimit* allocation) {
  if (!(resources.extent == extent)) {
    resources = {};
    resources.extent = extent;
  }
  if (resources.unavailable) return false;
  const auto fallback = [&](std::string_view refusal) {
    resources = {};
    resources.extent = extent;
    resources.unavailable = true;
    resources.refusal = refusal;
    ATLANTIS_LOG_WARN("Temporal antialiasing unavailable for {}x{}: {}", extent.width, extent.height, refusal);
    return false;
  };
  const auto charge = [&] {
    if (!allocation) return std::uint64_t{0};
    allocation->maxBytes -= allocation->committedBytes;
    return allocation->committedBytes;
  };
  if (!temporalResolve_) {
    auto resolve = createFullscreenHdrPipeline("temporal_antialiasing/resolve", "taa_resolve", 4,
                                               sizeof(TemporalResolveConstants), false);
    auto linear = device_->createSampler({.filter = rhi::Filter::Linear, .debugName = ATL_DEBUG_NAME("taa_linear")});
    if (!resolve || linear.isErr()) return fallback("taa-pipeline");
    if (!temporalComposite_) {
      temporalComposite_ = createFullscreenHdrPipeline("temporal_antialiasing/composite", "taa_composite", 1, 0, true);
      if (!temporalComposite_) return fallback("taa-pipeline");
    }
    temporalResolve_ = std::move(resolve);
    temporalLinear_ = std::move(linear.value());
  }
  if (!resources.history[0]) {
    const std::array names{ATL_DEBUG_NAME("taa_history_0"), ATL_DEBUG_NAME("taa_history_1")};
    for (std::size_t index = 0; index < names.size(); ++index) {
      auto image =
          device_->createHdrColorTarget({.extent = extent, .debugName = names[index], .allocation = allocation});
      if (image.isErr()) {
        return fallback(image.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "taa-budget" : "taa-history");
      }
      resources.historyBytes += charge();
      resources.history[index] = std::move(image.value());
    }
  }
  if (blend && !resources.composition) {
    auto composed = device_->createHdrColorTarget(
        {.extent = extent, .debugName = ATL_DEBUG_NAME("taa_composition"), .allocation = allocation});
    if (composed.isErr()) {
      return fallback(composed.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "taa-budget"
                                                                                         : "taa-composition");
    }
    resources.compositionBytes = charge();
    resources.composition = std::move(composed.value());
  } else if (!blend) {
    resources.composition.reset();
    resources.compositionBytes = 0;
  }
  if (!depth || !depth->isSampleable()) {
    auto sampled = device_->createTexture(
        {.extent = extent, .sampled = true, .debugName = ATL_DEBUG_NAME("taa_depth"), .allocation = allocation});
    if (sampled.isErr()) {
      return fallback(sampled.error() == rhi::TextureCreateError::BudgetExceeded ? "taa-budget" : "taa-depth");
    }
    resources.depthBytes = charge();
    depth = std::move(sampled.value());
  }
  return true;
}

TemporalAntialiasingInput SceneRenderPipeline::temporalInput(TemporalResources& resources,
                                                             const ViewCameraState& camera,
                                                             float exposureScale) const {
  const auto& p = camera.projection;
  const auto index = resources.next;
  const float safeExposureScale =
      std::isfinite(exposureScale) ? std::clamp(exposureScale, 1e-4f, 1e6f) : 1.0f;
  return {
      resources.valid ? resources.history[1U - index].get() : nullptr,
      *resources.history[index],
      resources.composition.get(),
      *temporalResolve_,
      *temporalComposite_,
      *shadowMapSampler_,
      *temporalLinear_,
      resources.initialized[index] ? rhi::ResourceState::ShaderRead : rhi::ResourceState::Undefined,
      {previousClipFromView(resources.previousClip, camera.view, camera.worldPosition),
       {1.0f / p[0], 1.0f / p[5], p[10], p[14]},
       {p[8], p[9]},
       {1.0f / static_cast<float>(resources.extent.width), 1.0f / static_cast<float>(resources.extent.height)},
       resources.valid ? 1U : 0U,
       safeExposureScale},
  };
}

ScreenSpaceDiffuseGiConstants SceneRenderPipeline::diffuseGiConstants(const ViewCameraState& camera,
                                                                      rhi::Extent2D extent) noexcept {
  const auto& p = camera.projection;
  return {{{1.0f / p[0], 1.0f / p[5], p[10], p[14]}, {extent.width, extent.height}, {p[8], p[9]}},
          {-camera.view[4], -camera.view[5], -camera.view[6], 0.0f}};
}

DeferredDiffuseGiConstants SceneRenderPipeline::deferredDiffuseGiConstants(
    const ViewCameraState& camera, rhi::Extent2D extent,
    const std::array<float, 16>& previousClipFromCurrentView, float exposureScale, std::uint32_t frameIndex,
    bool historyValid, bool colorHistoryValid) noexcept {
  const auto& p = camera.projection;
  const float safeExposureScale =
      std::isfinite(exposureScale) ? std::clamp(exposureScale, 1e-4f, 1e6f) : 1.0f;
  return DeferredDiffuseGiConstants{
      .projection = {1.0f / p[0], 1.0f / p[5], p[10], p[14]},
      .extent = {extent.width, extent.height},
      .projectionOffset = {p[8], p[9]},
      .previousClipFromCurrentView = previousClipFromCurrentView,
      .exposureScale = safeExposureScale,
      .frameIndex = frameIndex,
      .historyValid = historyValid ? 1U : 0U,
      .colorHistoryValid = colorHistoryValid ? 1U : 0U,
  };
}

std::optional<ScreenSpaceDiffuseGiInput> SceneRenderPipeline::prepareDiffuseGi(
    DiffuseGiResources& resources, std::vector<rhi::Pipeline*>& draws, std::unique_ptr<rhi::Texture>& depth,
    std::span<const DrawItem> items, const ViewCameraState& camera, rhi::Extent2D extent,
    const AmbientOcclusionInput* ao, bool localShadow, bool temporal, bool isolated,
    rhi::AllocationLimit* allocation, bool hasVfxParticles) {
  if (resources.extent != extent) {
    resources = {};
    resources.extent = extent;
  }
  if (resources.unavailable) return std::nullopt;
  const auto fallback = [&](std::string_view reason) -> std::optional<ScreenSpaceDiffuseGiInput> {
    resources = {};
    resources.extent = extent;
    resources.unavailable = true;
    draws.clear();
    resources.refusal = reason;
    ATLANTIS_LOG_WARN("Screen-space diffuse GI unavailable for {}x{} ({}); using existing lighting", extent.width,
                      extent.height, reason);
    return std::nullopt;
  };
  const auto shader = [&](std::string_view shaderId, std::string_view name, rhi::VertexInputLayout layout,
                          std::uint32_t textures, std::uint32_t push, bool depthAttachment,
                          bool sky) -> std::unique_ptr<rhi::Pipeline> {
    (void)name;
    const auto* artifact = shaders_.findArtifact(shaderId);
    if (!artifact) return {};
    const auto vertex = readSpirvFile(artifact->vertexSpirv);
    const auto fragment = readSpirvFile(artifact->fragmentSpirv);
    if (!vertex || !fragment) return {};
    auto pipeline = device_->createPipeline({
        .vertexShader = {vertex->data(), vertex->size()},
        .fragmentShader = {fragment->data(), fragment->size()},
        .vertexInputLayout = std::move(layout),
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = push,
        .sampledTextureBindingCount = textures,
        .hasCameraUniformBinding = sky,
        .hasDepthAttachment = depthAttachment,
        .depthWriteEnabled = false,
        .depthTestEnabled = sky,
        .hasDiffuseGiAttachments = sky,
        .debugName = ATL_DEBUG_NAME(name),
    });
    return pipeline.isOk() ? std::move(pipeline.value()) : nullptr;
  };
  bool blend = hasVfxParticles;
  using GiVariant = MaterialVariantRequest::DiffuseGi;
  const auto materialVariant = [&](std::size_t i) -> GiVariant {
    const auto& item = items[i];
    return {localShadow && item.localShadowPipeline, ao && ao->receivers[i].pipeline, item.omitEnvironmentSpecular};
  };
  const auto variantIndex = [](const GiVariant& variant) {
    return (variant.localShadow ? 1U : 0U) + (variant.ambientOcclusion ? 2U : 0U) + (variant.omitSpecular ? 4U : 0U);
  };
  auto conservativeProjection = camera.projection;
  conservativeProjection[0] *= static_cast<float>(extent.width) / (static_cast<float>(extent.width) + 2.0f);
  conservativeProjection[5] *= static_cast<float>(extent.height) / (static_cast<float>(extent.height) + 2.0f);
  const auto clip = cameraViewProjection(camera.view, conservativeProjection);
  draws.assign(items.size(), nullptr);
  for (auto& [material, variants] : resources.materialPipelines) variants.used = 0;
  for (std::size_t i = 0; i < items.size(); ++i) {
    const auto& item = items[i];
    if (isTransparentAlphaMode(item.material->alphaMode())) {
      blend = true;
      continue;
    }
    const auto& bounds = item.mesh->localBounds();
    if (bounds && !overlapsPlanarFrustum(clip, item.objectToWorld, bounds->minimum, bounds->maximum)) continue;
    resources.materialPipelines[item.material].used |= 1U << variantIndex(materialVariant(i));
  }
  std::erase_if(resources.materialPipelines, [](const auto& entry) { return entry.second.used == 0; });
  for (auto& [material, variants] : resources.materialPipelines) {
    for (std::size_t key = 0; key < variants.pipelines.size(); ++key) {
      if (!(variants.used & (1U << key))) variants.pipelines[key].reset();
    }
  }
  for (std::size_t i = 0; i < items.size(); ++i) {
    const auto& item = items[i];
    if (isTransparentAlphaMode(item.material->alphaMode())) continue;
    const auto& bounds = item.mesh->localBounds();
    if (bounds && !overlapsPlanarFrustum(clip, item.objectToWorld, bounds->minimum, bounds->maximum)) continue;
    const auto variant = materialVariant(i);
    auto& pipeline = resources.materialPipelines[item.material].pipelines[variantIndex(variant)];
    if (!pipeline) {
      std::uint32_t unused = 0;
      pipeline = buildMaterialVariantPipeline(
          *item.material, MaterialVariantRequest{.isolated = isolated, .diffuseGi = variant}, unused);
      if (!pipeline) return fallback("material pipeline");
    }
    draws[i] = pipeline.get();
  }
  const bool compositionHasDepth = !temporal && blend;
  auto& composition = diffuseGiComposition_[compositionHasDepth ? 1 : 0];
  const auto triangle = rhi::VertexInputLayout{sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}};
  if (!diffuseGiTrace_) {
    diffuseGiTrace_ = shader("ssgi/trace", "ssgi_trace", triangle, 3, sizeof(ScreenSpaceDiffuseGiConstants), false, false);
  }
  if (!composition) {
    composition = shader("ssgi/compose", "ssgi_compose", triangle, 4, sizeof(ScreenSpaceDiffuseGiConstants),
                         compositionHasDepth, false);
  }
  if (skyPipeline_ && !diffuseGiSky_) {
    diffuseGiSky_ = shader("ssgi/sky", "ssgi_sky", shaders_.sky.layout, 1, 0, true, true);
  }
  if (!diffuseGiTrace_ || !composition || (skyPipeline_ && !diffuseGiSky_)) return fallback("fullscreen pipeline");
  if (!resources.images[0]) {
    constexpr std::array<std::string_view, 4> names{
        "ssgi_diffuse_response", "ssgi_diffuse_fallback", "ssgi_half_radiance", "ssgi_composition"};
    for (std::size_t i = 0; i < names.size(); ++i) {
      const rhi::Extent2D size = i == 2 ? rhi::Extent2D{(extent.width + 1U) / 2U, (extent.height + 1U) / 2U} : extent;
      auto image = device_->createHdrColorTarget(
          {.extent = size, .debugName = ATL_DEBUG_NAME(names[i]), .allocation = allocation});
      if (image.isErr()) {
        return fallback(image.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "ssgi-budget" : names[i]);
      }
      if (allocation) {
        resources.imageBytes += allocation->committedBytes;
        allocation->maxBytes -= allocation->committedBytes;
      }
      resources.images[i] = std::move(image.value());
    }
  }
  if (!depth || !depth->isSampleable()) {
    auto created = device_->createTexture(
        {.extent = extent, .sampled = true, .debugName = ATL_DEBUG_NAME("ssgi_depth"), .allocation = allocation});
    if (created.isErr()) {
      return fallback(created.error() == rhi::TextureCreateError::BudgetExceeded ? "ssgi-budget" : "sampled depth");
    }
    if (allocation) {
      resources.depthBytes = allocation->committedBytes;
      allocation->maxBytes -= allocation->committedBytes;
    }
    depth = std::move(created.value());
  }
  return ScreenSpaceDiffuseGiInput{
      *resources.images[0], *resources.images[1], *resources.images[2], *resources.images[3],
      *diffuseGiTrace_,     *composition,         diffuseGiSky_.get(),  *shadowMapSampler_,
      draws,                diffuseGiConstants(camera, extent),         compositionHasDepth,
  };
}

std::string_view SceneRenderPipeline::prepareAmbientOcclusionTargets(AmbientOcclusionResources& resources,
                                                                     rhi::Extent2D extent, bool filteredDepth,
                                                                     const std::uint64_t* room) {
  if (filteredDepth && !ambientOcclusionDepthPipeline_) {
    if (!shaders_.shadowCast.populated()) return "ao-variant";
    auto pipeline = device_->createPipeline({
        .vertexShader = {shaders_.shadowCast.vertexSpirv.data(), shaders_.shadowCast.vertexSpirv.size()},
        .fragmentShader = {shaders_.shadowCast.fragmentSpirv.data(), shaders_.shadowCast.fragmentSpirv.size()},
        .vertexInputLayout = shaders_.shadowCast.layout,
        .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = sizeof(float) * 16,
        .hasColorAttachment = false,
        .debugName = ATL_DEBUG_NAME("pipeline:ao_camera_depth"),
    });
    if (pipeline.isErr()) return "ao-variant";
    ambientOcclusionDepthPipeline_ = std::move(pipeline.value());
  }
  if (!ambientOcclusionPipelines_[0]) {
    std::array<std::unique_ptr<rhi::Pipeline>, 2> pipelines;
    constexpr std::array<std::pair<std::string_view, std::string_view>, 2> stages = {
        {{"ambient_occlusion/ao", "ambient_occlusion"}, {"ambient_occlusion/resolve", "ambient_occlusion_resolve"}}};
    for (std::size_t i = 0; i < pipelines.size(); ++i) {
      const auto* artifact = shaders_.findArtifact(stages[i].first);
      if (!artifact) return "ao-variant";
      const auto vertex = readSpirvFile(artifact->vertexSpirv);
      const auto fragment = readSpirvFile(artifact->fragmentSpirv);
      if (!vertex || !fragment) return "ao-variant";
      auto pipeline = device_->createPipeline({
          .vertexShader = {vertex->data(), vertex->size()},
          .fragmentShader = {fragment->data(), fragment->size()},
          .vertexInputLayout = {sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}},
          .colorFormat = rhi::Format::Rgba8Unorm,
          .pushConstantSizeBytes = sizeof(AmbientOcclusionPassConstants),
          .sampledTextureBindingCount = static_cast<std::uint32_t>(i + 1),
          .hasCameraUniformBinding = false,
          .hasDepthAttachment = false,
          .debugName = ATL_DEBUG_NAME(stages[i].second),
      });
      if (pipeline.isErr()) return "ao-variant";
      pipelines[i] = std::move(pipeline.value());
    }
    ambientOcclusionPipelines_ = std::move(pipelines);
  }

  if (resources.halfImage) return {};
  rhi::AllocationLimit limit{room ? *room : 0};
  auto* const allocation = room ? &limit : nullptr;
  const auto charge = [&] {
    if (allocation) {
      resources.allocationBytes += limit.committedBytes;
      limit.maxBytes -= limit.committedBytes;
    }
  };
  std::unique_ptr<rhi::ShadowMap> depth;
  if (filteredDepth) {
    auto created = device_->createShadowMap(
        {.extent = extent, .debugName = ATL_DEBUG_NAME("ao_camera_depth"), .allocation = allocation});
    if (created.isErr()) {
      return created.error() == rhi::ShadowMapCreateError::BudgetExceeded ? "ao-budget" : "ao-allocation";
    }
    charge();
    depth = std::move(created.value());
  }
  const rhi::Extent2D halfExtent{extent.width / 2U + extent.width % 2U, extent.height / 2U + extent.height % 2U};
  auto half = device_->createOffscreenTarget({
      .extent = halfExtent,
      .format = rhi::Format::Rgba8Unorm,
      .sampled = true,
      .debugName = ATL_DEBUG_NAME("ao_half_visibility"),
      .allocation = allocation,
  });
  if (half.isErr()) {
    return half.error() == rhi::OffscreenTargetCreateError::BudgetExceeded ? "ao-budget" : "ao-allocation";
  }
  charge();
  auto full = device_->createOffscreenTarget({
      .extent = extent,
      .format = rhi::Format::Rgba8Unorm,
      .sampled = true,
      .debugName = ATL_DEBUG_NAME("ao_visibility"),
      .allocation = allocation,
  });
  if (full.isErr()) {
    return full.error() == rhi::OffscreenTargetCreateError::BudgetExceeded ? "ao-budget" : "ao-allocation";
  }
  charge();
  auto halfTarget = half.value()->acquireTarget();
  auto fullTarget = full.value()->acquireTarget();
  if (halfTarget.isErr() || fullTarget.isErr()) return "ao-allocation";
  resources.depth = std::move(depth);
  resources.halfImage = std::move(half.value());
  resources.fullImage = std::move(full.value());
  resources.halfTarget = std::move(halfTarget.value());
  resources.fullTarget = std::move(fullTarget.value());
  return {};
}

std::string_view SceneRenderPipeline::prepareDeferredAmbientOcclusionTargets(AmbientOcclusionResources& resources,
                                                                             rhi::Extent2D extent, bool filteredDepth,
                                                                             bool isolated, const std::uint64_t* room) {
  if (filteredDepth && !ambientOcclusionDepthPipeline_) {
    if (!shaders_.shadowCast.populated()) return "ao-variant";
    auto pipeline = device_->createPipeline({
        .vertexShader = {shaders_.shadowCast.vertexSpirv.data(), shaders_.shadowCast.vertexSpirv.size()},
        .fragmentShader = {shaders_.shadowCast.fragmentSpirv.data(), shaders_.shadowCast.fragmentSpirv.size()},
        .vertexInputLayout = shaders_.shadowCast.layout,
        .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = sizeof(float) * 16,
        .hasColorAttachment = false,
        .debugName = ATL_DEBUG_NAME("pipeline:ao_camera_depth"),
    });
    if (pipeline.isErr()) return "ao-variant";
    ambientOcclusionDepthPipeline_ = std::move(pipeline.value());
  }

  const auto makePipeline = [&](std::string_view logicalId, std::string_view debugName,
                                std::uint32_t bindings, bool hasCameraUniform) -> std::unique_ptr<rhi::Pipeline> {
    (void)debugName;
    const auto* artifact = shaders_.findArtifact(logicalId);
    if (!artifact) return {};
    const auto vertex = readSpirvFile(artifact->vertexSpirv);
    const auto fragment = readSpirvFile(artifact->fragmentSpirv);
    if (!vertex || !fragment) return {};
    auto pipeline = device_->createPipeline({
        .vertexShader = {vertex->data(), vertex->size()},
        .fragmentShader = {fragment->data(), fragment->size()},
        .vertexInputLayout = {sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}},
        .colorFormat = rhi::Format::Rgba8Unorm,
        .pushConstantSizeBytes = sizeof(DeferredAmbientOcclusionConstants),
        .sampledTextureBindingCount = bindings,
        .hasCameraUniformBinding = hasCameraUniform,
        .hasDepthAttachment = false,
        .isolatedBindingsOnly = isolated,
        .debugName = ATL_DEBUG_NAME(debugName),
    });
    return pipeline.isOk() ? std::move(pipeline.value()) : nullptr;
  };

  auto evalPipe = makePipeline("deferred/ao_evaluate", "deferred_ao_evaluate", 2, true);
  auto resolvePipe = makePipeline("deferred/ao_resolve", "deferred_ao_resolve", 4, false);
  auto linearSampler =
      device_->createSampler({.filter = rhi::Filter::Linear, .debugName = ATL_DEBUG_NAME("deferred_ao_linear")});
  if (!evalPipe || !resolvePipe || linearSampler.isErr()) return "ao-variant";

  rhi::AllocationLimit limit{room ? *room : 0};
  auto* const allocation = room ? &limit : nullptr;
  const auto charge = [&] {
    if (allocation) {
      resources.allocationBytes += limit.committedBytes;
      limit.maxBytes -= limit.committedBytes;
    }
  };
  std::unique_ptr<rhi::ShadowMap> depth;
  if (filteredDepth) {
    auto created = device_->createShadowMap(
        {.extent = extent, .debugName = ATL_DEBUG_NAME("ao_camera_depth"), .allocation = allocation});
    if (created.isErr()) {
      return created.error() == rhi::ShadowMapCreateError::BudgetExceeded ? "ao-budget" : "ao-allocation";
    }
    charge();
    depth = std::move(created.value());
  }
  auto raw = device_->createOffscreenTarget({
      .extent = extent,
      .format = rhi::Format::Rgba8Unorm,
      .sampled = true,
      .debugName = ATL_DEBUG_NAME("ao_raw_visibility"),
      .allocation = allocation,
  });
  if (raw.isErr()) {
    return raw.error() == rhi::OffscreenTargetCreateError::BudgetExceeded ? "ao-budget" : "ao-allocation";
  }
  charge();
  auto full0 = device_->createOffscreenTarget({
      .extent = extent,
      .format = rhi::Format::Rgba8Unorm,
      .sampled = true,
      .debugName = ATL_DEBUG_NAME("ao_visibility_0"),
      .allocation = allocation,
  });
  if (full0.isErr()) {
    return full0.error() == rhi::OffscreenTargetCreateError::BudgetExceeded ? "ao-budget" : "ao-allocation";
  }
  charge();
  std::unique_ptr<rhi::OffscreenTarget> full1;
  std::unique_ptr<rhi::RenderTarget> full1Target;
  if (!isolated) {
    auto created = device_->createOffscreenTarget({
        .extent = extent,
        .format = rhi::Format::Rgba8Unorm,
        .sampled = true,
        .debugName = ATL_DEBUG_NAME("ao_visibility_1"),
        .allocation = allocation,
    });
    if (created.isErr()) {
      return created.error() == rhi::OffscreenTargetCreateError::BudgetExceeded ? "ao-budget" : "ao-allocation";
    }
    charge();
    auto target = created.value()->acquireTarget();
    if (target.isErr()) return "ao-allocation";
    full1 = std::move(created.value());
    full1Target = std::move(target.value());
  }
  auto rawTarget = raw.value()->acquireTarget();
  auto full0Target = full0.value()->acquireTarget();
  if (rawTarget.isErr() || full0Target.isErr()) return "ao-allocation";

  resources.extent = extent;
  resources.depth = std::move(depth);
  resources.halfImage = std::move(raw.value());
  resources.fullImage = std::move(full0.value());
  resources.historyImage = std::move(full1);
  resources.halfTarget = std::move(rawTarget.value());
  resources.fullTarget = std::move(full0Target.value());
  resources.historyTarget = std::move(full1Target);
  resources.deferredEvaluatePipeline = std::move(evalPipe);
  resources.deferredResolvePipeline = std::move(resolvePipe);
  resources.linearSampler = std::move(linearSampler.value());
  resources.initialized = {};
  resources.next = 0;
  resources.frameIndex = 0;
  resources.valid = false;
  resources.deferredFullRes = true;
  return {};
}

AmbientOcclusionInput SceneRenderPipeline::ambientOcclusionInput(
    AmbientOcclusionResources& resources, const ViewCameraState& camera, rhi::Extent2D extent,
    std::span<const AmbientOcclusionReceiver> receivers, std::span<const std::uint32_t> casters,
    const ViewAmbientOcclusionSettings& params, const std::array<float, 16>& previousClipFromCurrentView,
    bool historyValid) {
  const auto& p = camera.projection;
  const AmbientOcclusionPassConstants constants{
      {{1.0f / p[0], 1.0f / p[5], p[10], p[14]}, {extent.width, extent.height}, {p[8], p[9]}},
      params.radius,
      params.intensity,
      params.maxRadiusPixels,
      0.0f,
  };
  if (resources.deferredFullRes && resources.deferredEvaluatePipeline && resources.deferredResolvePipeline) {
    const std::uint32_t curr = resources.historyTarget ? resources.next : 0U;
    const std::uint32_t prev = 1U - curr;
    auto& currTarget = (curr == 0U || !resources.historyTarget) ? *resources.fullTarget : *resources.historyTarget;
    rhi::RenderTarget* prevTarget = nullptr;
    if (historyValid && resources.historyTarget && resources.initialized[prev]) {
      prevTarget = (prev == 0U) ? resources.fullTarget.get() : resources.historyTarget.get();
    }
    const bool prevReady = prevTarget != nullptr;
    const DeferredAmbientOcclusionConstants defConstants{
        .previousClipFromCurrentView = previousClipFromCurrentView,
        .projection = {1.0f / p[0], 1.0f / p[5], p[10], p[14]},
        .extent = {extent.width, extent.height},
        .projectionOffset = {p[8], p[9]},
        .worldRadius = params.radius,
        .intensity = params.intensity,
        .maxRadiusPixels = params.maxRadiusPixels,
        .frameIndex = resources.frameIndex,
        .historyValid = prevReady ? 1U : 0U,
        .useGbufferNormal = resources.depth ? 0U : 1U,
    };
    return {resources.depth.get(),
            *resources.halfTarget,
            currTarget,
            resources.depth ? ambientOcclusionDepthPipeline_.get() : nullptr,
            *resources.deferredEvaluatePipeline,
            *resources.deferredResolvePipeline,
            *shadowMapSampler_,
            constants,
            receivers,
            casters,
            true,
            prevTarget,
            resources.linearSampler.get(),
            resources.initialized[curr] ? rhi::ResourceState::ShaderRead : rhi::ResourceState::Undefined,
            defConstants};
  }
  return {resources.depth.get(),
          *resources.halfTarget,
          *resources.fullTarget,
          resources.depth ? ambientOcclusionDepthPipeline_.get() : nullptr,
          *ambientOcclusionPipelines_[0],
          *ambientOcclusionPipelines_[1],
          *shadowMapSampler_,
          constants,
          receivers,
          casters};
}

std::optional<AmbientOcclusionInput> SceneRenderPipeline::prepareAmbientOcclusion(
    AmbientOcclusionResources& resources, AmbientOcclusionDraws& draws, std::span<const DrawItem> items,
    const ViewCameraState& camera, rhi::Extent2D extent, bool localShadow, bool isolated, const std::uint64_t* room,
    const ViewAmbientOcclusionSettings& params) {
  if (resources.extent.width != extent.width || resources.extent.height != extent.height) {
    resources.halfTarget.reset();
    resources.fullTarget.reset();
    resources.halfImage.reset();
    resources.fullImage.reset();
    resources.depth.reset();
    resources.allocationBytes = 0;
    resources.extent = extent;
    resources.unavailable = false;
  }
  if (resources.unavailable) return std::nullopt;
  const auto fallback = [&]() -> std::optional<AmbientOcclusionInput> {
    ATLANTIS_LOG_WARN("Ambient Occlusion unavailable for {}x{}; using the existing forward path", extent.width,
                      extent.height);
    resources.unavailable = true;
    return std::nullopt;
  };
  const auto clip = cameraViewProjection(camera.view, camera.projection);
  draws.receivers.assign(items.size(), {});
  draws.depthCasters.clear();
  draws.depthCasters.reserve(items.size());
  bool anyReceiver = false;
  for (std::uint32_t i = 0; i < items.size(); ++i) {
    const auto& item = items[i];
    const auto& material = *item.material;
    if (material.alphaMode() != MaterialAlphaMode::Opaque) continue;
    if (mayContributeCameraDepth(item, clip)) draws.depthCasters.push_back(i);
    if (!receivesAmbientOcclusion(item, localShadow)) continue;
    const bool normal = material.normalMapTexture() != nullptr;
    const bool packed = material.metallicRoughnessMap() != nullptr;
    const bool materialAo = material.occlusionMap() != nullptr;
    const bool withShadow = localShadow && item.localShadowPipeline != nullptr;
    auto& cache = resources.pipelines[(withShadow ? 1U : 0U) + (item.omitEnvironmentSpecular ? 2U : 0U)];
    const auto binding =
        (normal ? 6U : 5U) + (packed ? 1U : 0U) + (materialAo ? 1U : 0U) + (withShadow ? 1U : 0U) + 1U;
    auto found = cache.find(&material);
    if (found == cache.end()) {
      std::string logicalId = withShadow ? "ao/local_shadow/" : "ao/";
      logicalId += normal ? "pbr_ibl_normal_map" : "pbr_ibl";
      if (materialAo) logicalId += packed ? "_occlusion_packed" : "_occlusion";
      const auto* artifact = shaders_.findArtifact(logicalId);
      if (!artifact) return fallback();
      const auto vertex = readSpirvFile(artifact->vertexSpirv);
      const auto fragment = readSpirvFile(artifact->fragmentSpirv);
      if (!vertex || !fragment) return fallback();
      std::vector<rhi::SpecializationConstant> spec;
      if (item.omitEnvironmentSpecular) {
        spec.push_back(rhi::SpecializationConstant{.constantId = 0, .value = 1U});
      }
      auto pipeline = device_->createPipeline({
          .vertexShader = {vertex->data(), vertex->size()},
          .fragmentShader = {fragment->data(), fragment->size()},
          .vertexInputLayout = normal ? shaders_.pbrIblNormalMap.layout : shaders_.pbrIbl.layout,
          .colorFormat = rhi::HdrFormat::Rgba16Float,
          .depthFormat = rhi::DepthFormat::D32Sfloat,
          .pushConstantSizeBytes = 128,
          .sampledTextureBindingCount = binding,
          .isolatedBindingsOnly = isolated,
          .fragmentSpecializationConstants = spec,
          .debugName = ATL_DEBUG_NAME("pipeline:" + logicalId),
      });
      if (pipeline.isErr()) return fallback();
      found = cache.emplace(&material, std::move(pipeline.value())).first;
    }
    draws.receivers[i] = {found->second.get(), binding};
    anyReceiver = true;
  }
  if (!anyReceiver) return std::nullopt;
  if (const auto failure = prepareAmbientOcclusionTargets(resources, extent, true, room); !failure.empty()) {
    if (room) {
      ATLANTIS_LOG_INFO("Forward AO targets declined reason={} partial_bytes={}", failure, resources.allocationBytes);
    }
    return fallback();
  }
  return ambientOcclusionInput(resources, camera, extent, draws.receivers, draws.depthCasters, params);
}

// =============================================================================
// Spec 0247 / ADR 0288 D5: Static-mesh hardware GPU instancing orchestration.
// =============================================================================

namespace {

[[nodiscard]] std::uint64_t hashMix64(std::uint64_t x) noexcept {
  x += 0x9e3779b97f4a7c15ULL;
  x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9ULL;
  x = (x ^ (x >> 27)) * 0x94d049bb133111ebULL;
  return x ^ (x >> 31);
}

[[nodiscard]] std::uint64_t makeBatchKey(std::uintptr_t a, std::uintptr_t b, std::uint64_t tag) noexcept {
  const std::uint64_t h = hashMix64(static_cast<std::uint64_t>(a) ^ (hashMix64(static_cast<std::uint64_t>(b)) + tag));
  return h == 0 ? 1ULL : h;
}

class FlatBatchCounter {
 public:
  FlatBatchCounter(std::vector<SceneRenderView::BatchCountSlot>& table, std::uint32_t& stamp, std::size_t maxEntries)
      : table_(table), stamp_(stamp) {
    std::size_t cap = 64;
    const std::size_t target = std::max<std::size_t>(64, maxEntries * 2 + 16);
    while (cap < target) cap <<= 1U;
    if (table_.size() < cap) {
      table_.assign(cap, {});
      stamp_ = 0;
    }
    ++stamp_;
    if (stamp_ == 0) {
      std::ranges::fill(table_, SceneRenderView::BatchCountSlot{});
      stamp_ = 1;
    }
    mask_ = table_.size() - 1;
  }

  std::uint32_t increment(std::uint64_t key) noexcept {
    std::size_t idx = static_cast<std::size_t>(key) & mask_;
    while (true) {
      auto& slot = table_[idx];
      if (slot.stamp != stamp_) {
        slot.key = key;
        slot.count = 1;
        slot.stamp = stamp_;
        return 1;
      }
      if (slot.key == key) {
        return ++slot.count;
      }
      idx = (idx + 1) & mask_;
    }
  }

  [[nodiscard]] std::uint32_t countOf(std::uint64_t key) const noexcept {
    std::size_t idx = static_cast<std::size_t>(key) & mask_;
    while (true) {
      const auto& slot = table_[idx];
      if (slot.stamp != stamp_) return 0;
      if (slot.key == key) return slot.count;
      idx = (idx + 1) & mask_;
    }
  }

 private:
  std::vector<SceneRenderView::BatchCountSlot>& table_;
  std::uint32_t& stamp_;
  std::size_t mask_ = 0;
};

[[nodiscard]] std::uint32_t baseMaterialSamplerCount(const Material& material) noexcept {
  const bool ibl = material.environmentBinding() == MaterialEnvironmentBinding::Ibl;
  const bool normal = material.normalMapTexture() != nullptr;
  switch (material.pushConstantLayout()) {
    case MaterialPushConstantLayout::ObjectToWorldOnly:
      return material.sampledTexture() != nullptr ? 1U : 0U;
    case MaterialPushConstantLayout::PbrDirectLit:
      return normal ? (ibl ? 6U : 4U) : (ibl ? 5U : 3U);
    case MaterialPushConstantLayout::PbrClearcoat:
    case MaterialPushConstantLayout::PbrSheen:
    case MaterialPushConstantLayout::PbrAnisotropic:
      return normal ? 5U : 4U;
    case MaterialPushConstantLayout::PbrTerrainSplat:
      return ibl ? 8U : 6U;
    case MaterialPushConstantLayout::PbrTerrainSplatArray:
      return ibl ? 9U : 7U;
  }
  return 0U;
}

}  // namespace

rhi::VertexInputLayout SceneRenderPipeline::withInstanceStream(const rhi::VertexInputLayout& base) {
  rhi::VertexInputLayout layout = base;
  layout.instanceStrideBytes = sizeof(float) * 16;
  layout.instanceAttributes = {
      {.location = 4, .offsetBytes = 0, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 5, .offsetBytes = 16, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 6, .offsetBytes = 32, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 7, .offsetBytes = 48, .format = rhi::VertexAttributeFormat::Float4},
  };
  return layout;
}

rhi::VertexInputLayout SceneRenderPipeline::withSkinnedInstanceStream(const rhi::VertexInputLayout& base) {
  rhi::VertexInputLayout layout = base;
  layout.instanceStrideBytes = sizeof(SkinningInstanceRecord);
  layout.instanceAttributes = {
      {.location = 4, .offsetBytes = 0, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 5, .offsetBytes = 16, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 6, .offsetBytes = 32, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 7, .offsetBytes = 48, .format = rhi::VertexAttributeFormat::Float4},
      {.location = 8, .offsetBytes = 64, .format = rhi::VertexAttributeFormat::Uint},
  };
  layout.secondaryVertexStrideBytes = 24U;
  layout.secondaryVertexAttributes = {
      {.location = 9, .offsetBytes = 0, .format = rhi::VertexAttributeFormat::Uint16x4},
      {.location = 10, .offsetBytes = 8, .format = rhi::VertexAttributeFormat::Float4},
  };
  return layout;
}

const std::vector<std::uint32_t>* SceneRenderPipeline::loadInstancedVertexSpirv(std::string_view shaderId,
                                                                                std::vector<std::uint32_t>& cache,
                                                                                bool& attempted) {
  if (!cache.empty()) return &cache;
  if (attempted) return nullptr;
  attempted = true;
  const auto* artifact = shaders_.findArtifact(shaderId);
  if (!artifact) return nullptr;
  const auto loaded = readSpirvFile(artifact->vertexSpirv);
  if (!loaded || loaded->empty()) return nullptr;
  cache = *loaded;
  return &cache;
}

std::unique_ptr<rhi::Pipeline> SceneRenderPipeline::buildInstancedMaterialPipeline(const Material& material,
                                                                                   InstancedPassVariant variant,
                                                                                   bool omitEnvironmentSpecular,
                                                                                   bool skinned) {
  if (material.pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplat ||
      material.pushConstantLayout() == MaterialPushConstantLayout::PbrTerrainSplatArray) return {};
  const bool blend = material.alphaMode() == MaterialAlphaMode::Blend;
  const bool additive = material.alphaMode() == MaterialAlphaMode::Additive;
  const bool transparent = blend || additive;
  // Spec 0261 R4 / ADR 0298 D3: static transparent (Blend/Additive) materials reuse
  // the existing instanced vertex SPIR-Vs in Forward and ForwardLocalShadow passes only.
  if (transparent &&
      (skinned || (variant != InstancedPassVariant::Forward && variant != InstancedPassVariant::ForwardLocalShadow))) {
    return {};
  }
  using Layout = MaterialPushConstantLayout;
  using Words = std::vector<std::uint32_t>;
  const bool ibl = material.environmentBinding() == MaterialEnvironmentBinding::Ibl;
  const bool normal = material.normalMapTexture() != nullptr;
  const bool packed = material.metallicRoughnessMap() != nullptr;
  const bool occlusion = material.occlusionMap() != nullptr;
  const bool needsTangent = normal || material.pushConstantLayout() == Layout::PbrAnisotropic;

  // Select instanced or GPU-skinned vertex SPIR-V + matching per-vertex layout.
  const Words* vertex = nullptr;
  const rhi::VertexInputLayout* baseLayout = nullptr;
  switch (material.pushConstantLayout()) {
    case Layout::ObjectToWorldOnly:
      if (material.isLitTextured()) {
        vertex = skinned ? loadInstancedVertexSpirv("skinned/lit_pbr", skinnedLitPbrVertSpirv_,
                                                    skinnedVertLoadAttempted_[2])
                         : loadInstancedVertexSpirv("instanced/lit_pbr", instancedLitPbrVertSpirv_,
                                                    instancedVertLoadAttempted_[2]);
        baseLayout = &shaders_.litTextured.layout;
      } else if (material.sampledTexture()) {
        vertex = skinned ? loadInstancedVertexSpirv("skinned/unlit_textured", skinnedUnlitTexturedVertSpirv_,
                                                    skinnedVertLoadAttempted_[1])
                         : loadInstancedVertexSpirv("instanced/unlit_textured", instancedUnlitTexturedVertSpirv_,
                                                    instancedVertLoadAttempted_[1]);
        baseLayout = &shaders_.unlitTextured.layout;
      } else {
        vertex = skinned ? loadInstancedVertexSpirv("skinned/minimal_mesh", skinnedMinimalMeshVertSpirv_,
                                                    skinnedVertLoadAttempted_[0])
                         : loadInstancedVertexSpirv("instanced/minimal_mesh", instancedMinimalMeshVertSpirv_,
                                                    instancedVertLoadAttempted_[0]);
        baseLayout = &shaders_.minimalMesh.layout;
      }
      break;
    case Layout::PbrDirectLit:
    case Layout::PbrClearcoat:
    case Layout::PbrSheen:
    case Layout::PbrAnisotropic:
      if (needsTangent) {
        vertex = skinned ? loadInstancedVertexSpirv("skinned/lit_pbr_normal_map", skinnedLitPbrNormalMapVertSpirv_,
                                                    skinnedVertLoadAttempted_[3])
                         : loadInstancedVertexSpirv("instanced/lit_pbr_normal_map", instancedLitPbrNormalMapVertSpirv_,
                                                    instancedVertLoadAttempted_[3]);
        baseLayout = ibl ? &shaders_.pbrIblNormalMap.layout : &shaders_.pbrDirectLitNormalMap.layout;
      } else {
        vertex = skinned ? loadInstancedVertexSpirv("skinned/lit_pbr", skinnedLitPbrVertSpirv_,
                                                    skinnedVertLoadAttempted_[2])
                         : loadInstancedVertexSpirv("instanced/lit_pbr", instancedLitPbrVertSpirv_,
                                                    instancedVertLoadAttempted_[2]);
        baseLayout = ibl ? &shaders_.pbrIbl.layout : &shaders_.pbrDirectLit.layout;
      }
      break;
    case Layout::PbrTerrainSplat:
    case Layout::PbrTerrainSplatArray:
      return {};
  }
  if (!vertex || !baseLayout || baseLayout->attributes.empty()) return {};

  // Select matching fragment SPIR-V, push constant size, sampler count, and attachment layout.
  const Words* fragment = nullptr;
  std::optional<Words> loadedFragment;
  std::uint32_t pushBytes = 0;
  std::uint32_t samplerCount = 0;
  auto colorLayout = rhi::ColorAttachmentLayout::Default;
  std::vector<rhi::SpecializationConstant> vertSpec;
  std::vector<rhi::SpecializationConstant> fragSpec;

  const auto pushBytesFor = [&](Layout l) noexcept -> std::uint32_t {
    if (!skinned && (l != Layout::ObjectToWorldOnly || material.isLitTextured())) {
      // Spec 0289 / ADR 0326 D3: instanced/lit_pbr* vertex shaders declare the 128 B wind push-constant block.
      return 128U;
    }
    switch (l) {
      case Layout::ObjectToWorldOnly:
        return 0U;
      case Layout::PbrDirectLit:
      case Layout::PbrSheen:
        return 128U;
      case Layout::PbrClearcoat:
      case Layout::PbrAnisotropic:
        return 112U;
      case Layout::PbrTerrainSplat:
      case Layout::PbrTerrainSplatArray:
        return 128U;
    }
    return 0U;
  };
  pushBytes = pushBytesFor(material.pushConstantLayout());
  if (!skinned && material.pushConstantLayout() == Layout::PbrDirectLit) {
    vertSpec.push_back(rhi::SpecializationConstant{.constantId = 0, .value = 1U});
  }

  if (variant == InstancedPassVariant::Forward) {
    if (material.pushConstantLayout() == Layout::PbrDirectLit && ibl && packed && !occlusion) return {};
    switch (material.pushConstantLayout()) {
      case Layout::ObjectToWorldOnly:
        fragment = material.isLitTextured()
                       ? &shaders_.litTextured.fragmentSpirv
                       : (material.sampledTexture() ? &shaders_.unlitTextured.fragmentSpirv
                                                    : &shaders_.minimalMesh.fragmentSpirv);
        break;
      case Layout::PbrDirectLit:
        if (ibl && normal) {
          fragment = occlusion
                         ? (packed ? &shaders_.occlusionNormalPackedFragmentSpirv : &shaders_.occlusionNormalFragmentSpirv)
                         : &shaders_.pbrIblNormalMap.fragmentSpirv;
        } else if (ibl) {
          fragment = occlusion ? (packed ? &shaders_.occlusionPackedFragmentSpirv : &shaders_.occlusionFragmentSpirv)
                               : &shaders_.pbrIbl.fragmentSpirv;
        } else if (normal) {
          fragment = packed ? &shaders_.packedNormalFragmentSpirv : &shaders_.pbrDirectLitNormalMap.fragmentSpirv;
        } else {
          fragment = packed ? &shaders_.packedFragmentSpirv : &shaders_.pbrDirectLit.fragmentSpirv;
        }
        break;
      case Layout::PbrClearcoat:
        fragment = normal ? &shaders_.pbrClearcoatIblNormalMap.fragmentSpirv : &shaders_.pbrClearcoatIbl.fragmentSpirv;
        break;
      case Layout::PbrSheen:
        fragment = normal ? &shaders_.pbrSheenIblNormalMap.fragmentSpirv : &shaders_.pbrSheenIbl.fragmentSpirv;
        break;
      case Layout::PbrAnisotropic:
        fragment =
            normal ? &shaders_.pbrAnisotropicIblNormalMap.fragmentSpirv : &shaders_.pbrAnisotropicIbl.fragmentSpirv;
        break;
      case Layout::PbrTerrainSplat:
      case Layout::PbrTerrainSplatArray:
        return {};
    }
    samplerCount = baseMaterialSamplerCount(material) + (packed ? 1U : 0U) + (occlusion ? 1U : 0U);
  } else if (variant == InstancedPassVariant::ForwardLocalShadow) {
    const bool lit = material.isLitTextured();
    if (!lit && material.pushConstantLayout() != Layout::PbrDirectLit) return {};
    if (ibl && packed && !occlusion) return {};
    std::string shader = lit ? "lit_textured" : (ibl ? "pbr_ibl" : "pbr_direct_lit");
    if (normal) shader += "_normal_map";
    if (ibl && occlusion) {
      shader += packed ? "_occlusion_packed" : "_occlusion";
    } else if (packed) {
      shader += "_metallic_roughness";
    }
    const auto* artifact = shaders_.findArtifact("local_shadow/" + shader);
    if (!artifact) return {};
    loadedFragment = readSpirvFile(artifact->fragmentSpirv);
    if (!loadedFragment || loadedFragment->empty()) return {};
    fragment = &*loadedFragment;
    samplerCount = pbrOrLitBaseSampledBindings(material) + (packed ? 1U : 0U) + (occlusion ? 1U : 0U) + 1U;
    if (omitEnvironmentSpecular && ibl && !lit) {
      fragSpec.push_back(rhi::SpecializationConstant{.constantId = 0, .value = 1U});
    }
  } else if (variant == InstancedPassVariant::ForwardAo || variant == InstancedPassVariant::ForwardAoLocalShadow) {
    if (material.pushConstantLayout() != Layout::PbrDirectLit || !ibl) return {};
    if (packed && !occlusion) return {};
    const bool withShadow = variant == InstancedPassVariant::ForwardAoLocalShadow;
    std::string logicalId = withShadow ? "ao/local_shadow/" : "ao/";
    logicalId += normal ? "pbr_ibl_normal_map" : "pbr_ibl";
    if (occlusion) logicalId += packed ? "_occlusion_packed" : "_occlusion";
    const auto* artifact = shaders_.findArtifact(logicalId);
    if (!artifact) return {};
    loadedFragment = readSpirvFile(artifact->fragmentSpirv);
    if (!loadedFragment || loadedFragment->empty()) return {};
    fragment = &*loadedFragment;
    samplerCount = (normal ? 6U : 5U) + (packed ? 1U : 0U) + (occlusion ? 1U : 0U) + (withShadow ? 1U : 0U) + 1U;
    if (omitEnvironmentSpecular) {
      fragSpec.push_back(rhi::SpecializationConstant{.constantId = 0, .value = 1U});
    }
  } else {
    // DeferredOpaqueRecords / DeferredPassthrough / DeferredPassthroughLocalShadow.
    colorLayout = rhi::ColorAttachmentLayout::ThreeHdr;
    const bool pointReceiver = variant == InstancedPassVariant::DeferredPassthroughLocalShadow;
    const auto logicalId = deferredMaterialShader(material, pointReceiver);
    const auto* artifact = shaders_.findArtifact(logicalId);
    if (!artifact) return {};
    loadedFragment = readSpirvFile(artifact->fragmentSpirv);
    if (!loadedFragment || loadedFragment->empty()) return {};
    fragment = &*loadedFragment;
    if (material.pushConstantLayout() == Layout::PbrDirectLit) {
      samplerCount = 2U + (normal ? 1U : 0U) + (packed ? 1U : 0U) + (occlusion ? 1U : 0U);
    } else {
      samplerCount = baseMaterialSamplerCount(material) + (packed ? 1U : 0U) + (occlusion ? 1U : 0U) +
                     (material.isLitTextured() && pointReceiver ? 1U : 0U);
    }
  }

  if (!fragment || fragment->empty()) return {};
  const bool lit = material.isLitTextured();
  if (blend && !lit) {
    fragSpec.push_back(rhi::SpecializationConstant{.constantId = 1, .value = 1U});
  }
  const rhi::ColorBlendMode colorBlendMode =
      blend ? (lit ? rhi::ColorBlendMode::AlphaBlend : rhi::ColorBlendMode::PremultipliedAlpha)
            : (additive ? rhi::ColorBlendMode::Additive : rhi::ColorBlendMode::Disabled);
  const rhi::CullMode cullMode = (blend && !lit) ? rhi::CullMode::Back : rhi::CullMode::None;
  auto created = device_->createPipeline({
      .vertexShader = {vertex->data(), vertex->size()},
      .fragmentShader = {fragment->data(), fragment->size()},
      .vertexInputLayout = skinned ? withSkinnedInstanceStream(*baseLayout) : withInstanceStream(*baseLayout),
      .colorFormat = rhi::HdrFormat::Rgba16Float,
      .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = pushBytes,
      .sampledTextureBindingCount = samplerCount,
      .depthWriteEnabled = !transparent,
      .colorBlendMode = colorBlendMode,
      .cullMode = cullMode,
      .colorAttachmentLayout = colorLayout,
      .vertexSpecializationConstants = vertSpec,
      .fragmentSpecializationConstants = fragSpec,
      .hasVertexStorageBuffer = skinned,
      .debugName = skinned ? ATL_DEBUG_NAME("pipeline:skinned:material") : ATL_DEBUG_NAME("pipeline:instanced:material"),
  });
  return created.isOk() ? std::move(created.value()) : nullptr;
}

rhi::Pipeline* SceneRenderPipeline::ensureInstancedShadowCastPipeline() {
  if (instancedShadowCastPipeline_) return instancedShadowCastPipeline_.get();
  if (instancedShadowCastAttempted_) return nullptr;
  instancedShadowCastAttempted_ = true;
  if (shaders_.shadowCast.fragmentSpirv.empty() || shaders_.shadowCast.layout.attributes.empty()) return nullptr;
  const auto* vert = loadInstancedVertexSpirv("instanced/shadow_cast", instancedShadowCastVertSpirv_,
                                              instancedVertLoadAttempted_[4]);
  if (!vert) return nullptr;
  auto created = device_->createPipeline({
      .vertexShader = {vert->data(), vert->size()},
      .fragmentShader = {shaders_.shadowCast.fragmentSpirv.data(), shaders_.shadowCast.fragmentSpirv.size()},
      .vertexInputLayout = withInstanceStream(shaders_.shadowCast.layout),
      .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 0,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .hasColorAttachment = false,
      .debugName = ATL_DEBUG_NAME("pipeline:instanced:shadow_cast"),
  });
  if (created.isOk()) instancedShadowCastPipeline_ = std::move(created.value());
  return instancedShadowCastPipeline_.get();
}

rhi::Pipeline* SceneRenderPipeline::ensureInstancedCascadeOpaquePipeline() {
  if (instancedCascadeOpaquePipeline_) return instancedCascadeOpaquePipeline_.get();
  if (instancedCascadeOpaqueAttempted_) return nullptr;
  instancedCascadeOpaqueAttempted_ = true;
  if (shaders_.shadowCast.layout.attributes.empty()) return nullptr;
  const auto* vert = loadInstancedVertexSpirv("instanced/shadow_cast_clip", instancedShadowCastClipVertSpirv_,
                                              instancedVertLoadAttempted_[5]);
  const auto* baseArtifact = shaders_.findArtifact("local_shadow/cast");
  if (!vert || !baseArtifact) return nullptr;
  const auto frag = readSpirvFile(baseArtifact->fragmentSpirv);
  if (!frag || frag->empty()) return nullptr;
  auto created = device_->createPipeline({
      .vertexShader = {vert->data(), vert->size()},
      .fragmentShader = {frag->data(), frag->size()},
      .vertexInputLayout = withInstanceStream(shaders_.shadowCast.layout),
      .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 112,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .hasColorAttachment = false,
      .debugName = ATL_DEBUG_NAME("pipeline:instanced:shadow_cast_clip"),
  });
  if (created.isOk()) instancedCascadeOpaquePipeline_ = std::move(created.value());
  return instancedCascadeOpaquePipeline_.get();
}

rhi::Pipeline* SceneRenderPipeline::ensureInstancedMaskShadowPipeline(MaskShadowCasterCache& cache,
                                                                      const Material& material, bool skinned) {
  if (!material.sampledTexture() || !material.sampler()) return nullptr;
  const MaskShadowCasterKey key{material.sampledTexture(), material.sampler()};
  if (const auto it = cache.find(key); it != cache.end()) return it->second.get();
  const auto* vert = skinned
                         ? loadInstancedVertexSpirv("skinned/shadow_cast_mask", skinnedShadowCastMaskVertSpirv_,
                                                    skinnedVertLoadAttempted_[6])
                         : loadInstancedVertexSpirv("instanced/shadow_cast_mask", instancedShadowCastMaskVertSpirv_,
                                                    instancedVertLoadAttempted_[6]);
  if (!vert || shaders_.unlitTextured.layout.attributes.empty()) return nullptr;
  if (maskShadowFragmentSpirv_.empty()) {
    const auto* artifact = shaders_.findArtifact("shadow_cast/mask");
    if (!artifact) return nullptr;
    const auto frag = readSpirvFile(artifact->fragmentSpirv);
    if (!frag || frag->empty()) return nullptr;
    maskShadowFragmentSpirv_ = *frag;
  }
  auto created = device_->createPipeline({
      .vertexShader = {vert->data(), vert->size()},
      .fragmentShader = {maskShadowFragmentSpirv_.data(), maskShadowFragmentSpirv_.size()},
      .vertexInputLayout = skinned ? withSkinnedInstanceStream(shaders_.unlitTextured.layout)
                                   : withInstanceStream(shaders_.unlitTextured.layout),
      .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = skinned ? 80U : 112U,
      .sampledTextureBindingCount = 1,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .hasColorAttachment = false,
      .cullMode = rhi::CullMode::None,
      .hasVertexStorageBuffer = skinned,
      .debugName = skinned ? ATL_DEBUG_NAME("pipeline:skinned:shadow_cast_mask")
                           : ATL_DEBUG_NAME("pipeline:instanced:shadow_cast_mask"),
  });
  if (created.isErr()) return nullptr;
  return cache.emplace(key, std::move(created.value())).first->second.get();
}

rhi::Pipeline* SceneRenderPipeline::ensureSkinnedShadowCastPipeline() {
  if (skinnedShadowCastPipeline_) return skinnedShadowCastPipeline_.get();
  if (skinnedShadowCastAttempted_) return nullptr;
  skinnedShadowCastAttempted_ = true;
  if (shaders_.shadowCast.layout.attributes.empty() || shaders_.shadowCast.fragmentSpirv.empty()) return nullptr;
  const auto* vert = loadInstancedVertexSpirv("skinned/shadow_cast", skinnedShadowCastVertSpirv_,
                                              skinnedVertLoadAttempted_[4]);
  if (!vert) return nullptr;
  auto created = device_->createPipeline({
      .vertexShader = {vert->data(), vert->size()},
      .fragmentShader = {shaders_.shadowCast.fragmentSpirv.data(), shaders_.shadowCast.fragmentSpirv.size()},
      .vertexInputLayout = withSkinnedInstanceStream(shaders_.shadowCast.layout),
      .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 0,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .hasColorAttachment = false,
      .hasVertexStorageBuffer = true,
      .debugName = ATL_DEBUG_NAME("pipeline:skinned:shadow_cast"),
  });
  if (created.isOk()) skinnedShadowCastPipeline_ = std::move(created.value());
  return skinnedShadowCastPipeline_.get();
}

rhi::Pipeline* SceneRenderPipeline::ensureSkinnedCascadeOpaquePipeline() {
  if (skinnedCascadeOpaquePipeline_) return skinnedCascadeOpaquePipeline_.get();
  if (skinnedCascadeOpaqueAttempted_) return nullptr;
  skinnedCascadeOpaqueAttempted_ = true;
  if (shaders_.shadowCast.layout.attributes.empty()) return nullptr;
  const auto* vert = loadInstancedVertexSpirv("skinned/shadow_cast_clip", skinnedShadowCastClipVertSpirv_,
                                              skinnedVertLoadAttempted_[5]);
  const auto* baseArtifact = shaders_.findArtifact("local_shadow/cast");
  if (!vert || !baseArtifact) return nullptr;
  const auto frag = readSpirvFile(baseArtifact->fragmentSpirv);
  if (!frag || frag->empty()) return nullptr;
  auto created = device_->createPipeline({
      .vertexShader = {vert->data(), vert->size()},
      .fragmentShader = {frag->data(), frag->size()},
      .vertexInputLayout = withSkinnedInstanceStream(shaders_.shadowCast.layout),
      .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = sizeof(float) * 16,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .hasColorAttachment = false,
      .hasVertexStorageBuffer = true,
      .debugName = ATL_DEBUG_NAME("pipeline:skinned:shadow_cast_clip"),
  });
  if (created.isOk()) skinnedCascadeOpaquePipeline_ = std::move(created.value());
  return skinnedCascadeOpaquePipeline_.get();
}

std::optional<InstancingInput> SceneRenderPipeline::prepareInstancing(SceneRenderView& view,
                                                                      const PreparedLiveView& prepared,
                                                                      const LiveViewRecordBindings& bindings) {
  const auto drawItems = bindings.drawItems;
  const auto shadowItems = bindings.shadowCasterDrawItems;
  const bool windActive = bindings.wind.has_value() && bindings.wind->active();
  const bool hasCascades = bindings.directionalCascades != nullptr;
  const bool anyWindCascadeShadow =
      windActive && hasCascades &&
      std::ranges::any_of(shadowItems, [](const DrawItem& item) {
        return item.skinBuffer == nullptr && !isTransparentAlphaMode(item.material->alphaMode()) &&
               item.windAmplitude > 0.0f;
      });
  if (drawItems.size() < 2 && shadowItems.size() < 2 && !anyWindCascadeShadow) return std::nullopt;

  const bool deferredActive = prepared.deferredActive || bindings.deferredOverride != nullptr;
  const bool allowMainInstancing = drawItems.size() >= 2;

  const auto variantForMain = [&](std::size_t i, const DrawItem& item) -> std::optional<InstancedPassVariant> {
    if (item.skinBuffer != nullptr) return std::nullopt;
    if (bindings.planar != nullptr && item.planarReceiver) return std::nullopt;
    if (isTransparentAlphaMode(item.material->alphaMode())) {
      // Spec 0320 / ADR 0354: eligible Blend PbrDirectLit items draw via drawOne with their WorldProbe GI pipeline.
      if (prepared.deferredHasProbeWorldGi && item.material->alphaMode() == MaterialAlphaMode::Blend &&
          item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrDirectLit) {
        return std::nullopt;
      }
      // Spec 0261 R4 / ADR 0298 D3: transparent items render in Forward or drawBlends()
      // (DeferredBlend / TAA / DoF / SSGI) using Forward pipelines regardless of deferredActive.
      const bool hasLs = prepared.localShadow.has_value() && item.localShadowPipeline != nullptr;
      return hasLs ? InstancedPassVariant::ForwardLocalShadow : InstancedPassVariant::Forward;
    }
    if (prepared.diffuseGi.has_value()) return std::nullopt;
    if (deferredActive) {
      if (item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrDirectLit) {
        return InstancedPassVariant::DeferredOpaqueRecords;
      }
      return (prepared.localShadow.has_value() && item.material->isLitTextured())
                 ? InstancedPassVariant::DeferredPassthroughLocalShadow
                 : InstancedPassVariant::DeferredPassthrough;
    }
    const bool hasAo = prepared.ambientOcclusion.has_value() &&
                       i < prepared.ambientOcclusion->receivers.size() &&
                       prepared.ambientOcclusion->receivers[i].pipeline != nullptr;
    const bool hasLs = prepared.localShadow.has_value() && item.localShadowPipeline != nullptr;
    if (hasAo) return hasLs ? InstancedPassVariant::ForwardAoLocalShadow : InstancedPassVariant::ForwardAo;
    return hasLs ? InstancedPassVariant::ForwardLocalShadow : InstancedPassVariant::Forward;
  };

  // Pass 1: O(N) zero-alloc repetition detection to keep unique-mesh scenes at 0 B VRAM and 0 extra pipelines.
  std::uint32_t neededMainSlots = 0;
  std::uint32_t neededShadowSlots = 0;
  bool anyRepeatedMain = false;
  bool anyMainPipeline = false;
  bool anyRepeatedOpaqueShadow = false;
  bool anyRepeatedMaskShadow = false;
  bool anyMaskPipeline = false;

  if (allowMainInstancing) {
    FlatBatchCounter counter(view.instancingCountScratch, view.instancingCountStamp, drawItems.size());
    for (std::size_t i = 0; i < drawItems.size(); ++i) {
      const auto& item = drawItems[i];
      const auto variant = variantForMain(i, item);
      if (!variant) continue;
      const auto tag = static_cast<std::uint64_t>(*variant) | (item.omitEnvironmentSpecular ? 16ULL : 0ULL);
      const auto count = counter.increment(makeBatchKey(reinterpret_cast<std::uintptr_t>(item.material),
                                                        reinterpret_cast<std::uintptr_t>(item.mesh), tag));
      if (count == 2) {
        neededMainSlots += 2;
        anyRepeatedMain = true;
      } else if (count > 2) {
        ++neededMainSlots;
      }
    }
    if (anyRepeatedMain) {
      view.instancedMainPipelinesByDrawItem.assign(drawItems.size(), nullptr);
      for (std::size_t i = 0; i < drawItems.size(); ++i) {
        const auto& item = drawItems[i];
        const auto variant = variantForMain(i, item);
        if (!variant) continue;
        const auto tag = static_cast<std::uint64_t>(*variant) | (item.omitEnvironmentSpecular ? 16ULL : 0ULL);
        if (counter.countOf(makeBatchKey(reinterpret_cast<std::uintptr_t>(item.material),
                                         reinterpret_cast<std::uintptr_t>(item.mesh), tag)) < 2) {
          continue;
        }
        const InstancedPipelineKey key{item.material, *variant, item.omitEnvironmentSpecular};
        auto it = view.instancedMaterialPipelines.find(key);
        if (it == view.instancedMaterialPipelines.end()) {
          auto built = buildInstancedMaterialPipeline(*item.material, *variant, item.omitEnvironmentSpecular);
          it = view.instancedMaterialPipelines.emplace(key, std::move(built)).first;
        }
        view.instancedMainPipelinesByDrawItem[i] = it->second.get();
        if (it->second != nullptr) anyMainPipeline = true;
      }
    }
  }

  rhi::Pipeline* shadowCastPipeline = nullptr;
  rhi::Pipeline* cascadeOpaquePipeline = nullptr;
  if (shadowItems.size() >= 2 || anyWindCascadeShadow) {
    FlatBatchCounter counter(view.instancingCountScratch, view.instancingCountStamp, shadowItems.size());
    if (!hasCascades) {
      for (const auto& item : shadowItems) {
        if (item.skinBuffer != nullptr || isTransparentAlphaMode(item.material->alphaMode())) continue;
        const auto count = counter.increment(makeBatchKey(reinterpret_cast<std::uintptr_t>(item.mesh), 0, 1ULL));
        if (count == 2) {
          neededShadowSlots += 2;
          anyRepeatedOpaqueShadow = true;
        } else if (count > 2) {
          ++neededShadowSlots;
        }
      }
      if (anyRepeatedOpaqueShadow) shadowCastPipeline = ensureInstancedShadowCastPipeline();
    } else {
      const auto& cascades = *bindings.directionalCascades;
      std::uint32_t perCascadeSlots = 0;
      for (std::size_t i = 0; i < shadowItems.size(); ++i) {
        const auto& item = shadowItems[i];
        if (item.skinBuffer != nullptr || isTransparentAlphaMode(item.material->alphaMode())) continue;
        const bool itemWindActive = windActive && item.windAmplitude > 0.0f;
        const bool texturedMask =
            item.material->alphaMode() == MaterialAlphaMode::Mask &&
            i < cascades.maskPipelinesByDrawItem.size() && cascades.maskPipelinesByDrawItem[i] != nullptr &&
            item.material->sampledTexture() != nullptr && item.material->sampler() != nullptr;
        if (texturedMask) {
          const auto key = makeBatchKey(reinterpret_cast<std::uintptr_t>(item.material->sampledTexture()),
                                        reinterpret_cast<std::uintptr_t>(item.mesh),
                                        reinterpret_cast<std::uintptr_t>(item.material->sampler()) ^ 0x55AAULL);
          const auto count = counter.increment(key);
          if (itemWindActive) {
            ++perCascadeSlots;
            anyRepeatedMaskShadow = true;
          } else if (count == 2) {
            perCascadeSlots += 2;
            anyRepeatedMaskShadow = true;
          } else if (count > 2) {
            ++perCascadeSlots;
          }
        } else {
          const auto count = counter.increment(makeBatchKey(reinterpret_cast<std::uintptr_t>(item.mesh), 0, 2ULL));
          if (itemWindActive) {
            ++perCascadeSlots;
            anyRepeatedOpaqueShadow = true;
          } else if (count == 2) {
            perCascadeSlots += 2;
            anyRepeatedOpaqueShadow = true;
          } else if (count > 2) {
            ++perCascadeSlots;
          }
        }
      }
      neededShadowSlots = perCascadeSlots * 4U;
      if (anyRepeatedOpaqueShadow) cascadeOpaquePipeline = ensureInstancedCascadeOpaquePipeline();
      if (anyRepeatedMaskShadow) {
        view.instancedMaskShadowPipelinesByDrawItem.assign(shadowItems.size(), nullptr);
        for (std::size_t i = 0; i < shadowItems.size(); ++i) {
          const auto& item = shadowItems[i];
          if (item.skinBuffer != nullptr) continue;
          const bool texturedMask =
              item.material->alphaMode() == MaterialAlphaMode::Mask &&
              i < cascades.maskPipelinesByDrawItem.size() && cascades.maskPipelinesByDrawItem[i] != nullptr &&
              item.material->sampledTexture() != nullptr && item.material->sampler() != nullptr;
          if (!texturedMask) continue;
          const bool itemWindActive = windActive && item.windAmplitude > 0.0f;
          const auto key = makeBatchKey(reinterpret_cast<std::uintptr_t>(item.material->sampledTexture()),
                                        reinterpret_cast<std::uintptr_t>(item.mesh),
                                        reinterpret_cast<std::uintptr_t>(item.material->sampler()) ^ 0x55AAULL);
          if (!itemWindActive && counter.countOf(key) < 2) continue;
          view.instancedMaskShadowPipelinesByDrawItem[i] =
              ensureInstancedMaskShadowPipeline(view.instancedMaskShadowCasters, *item.material);
          if (view.instancedMaskShadowPipelinesByDrawItem[i] != nullptr) anyMaskPipeline = true;
        }
      }
    }
  }

  const bool hasAnyPipeline =
      anyMainPipeline || shadowCastPipeline != nullptr || cascadeOpaquePipeline != nullptr || anyMaskPipeline;
  const std::uint32_t totalNeeded =
      (anyMainPipeline ? neededMainSlots : 0U) +
      ((shadowCastPipeline != nullptr || cascadeOpaquePipeline != nullptr || anyMaskPipeline) ? neededShadowSlots : 0U);
  if (!hasAnyPipeline || totalNeeded == 0) return std::nullopt;

  if (!view.instanceBuffer || view.instanceCapacity < totalNeeded) {
    std::uint32_t newCap = view.instanceCapacity > 0 ? view.instanceCapacity : 1024U;
    while (newCap < totalNeeded) newCap *= 2U;
    auto created = device_->createBuffer({
        .purpose = rhi::BufferPurpose::Vertex,
        .sizeBytes = static_cast<std::size_t>(newCap) * (sizeof(float) * 16),
        .debugName = ATL_DEBUG_NAME("instance_transforms"),
    });
    if (created.isErr()) return std::nullopt;
    view.instanceBuffer = std::move(created.value());
    view.instanceCapacity = newCap;
  }

  return InstancingInput{
      .instanceBuffer = view.instanceBuffer.get(),
      .maxInstances = view.instanceCapacity,
      .mainPipelinesByDrawItem = anyRepeatedMain ? std::span<rhi::Pipeline* const>(view.instancedMainPipelinesByDrawItem)
                                                 : std::span<rhi::Pipeline* const>{},
      .shadowCastPipeline = shadowCastPipeline,
      .cascadeOpaquePipeline = cascadeOpaquePipeline,
      .cascadeMaskPipelinesByDrawItem =
          anyRepeatedMaskShadow ? std::span<rhi::Pipeline* const>(view.instancedMaskShadowPipelinesByDrawItem)
                                : std::span<rhi::Pipeline* const>{},
  };
}

std::optional<SkinningInput> SceneRenderPipeline::prepareSkinning(SceneRenderView& view,
                                                                  const PreparedLiveView& prepared,
                                                                  const LiveViewRecordBindings& bindings) {
  if (bindings.skinJointPaletteBuffer == nullptr) return std::nullopt;
  const auto drawItems = bindings.drawItems;
  const auto shadowItems = bindings.shadowCasterDrawItems;

  const bool deferredActive = prepared.deferredActive || bindings.deferredOverride != nullptr;
  const bool allowMainSkinning = !prepared.diffuseGi.has_value();
  const bool hasCascades = bindings.directionalCascades != nullptr;

  const auto variantForMain = [&](std::size_t i, const DrawItem& item) -> std::optional<InstancedPassVariant> {
    if (item.skinBuffer == nullptr) return std::nullopt;
    if (isTransparentAlphaMode(item.material->alphaMode())) return std::nullopt;
    if (bindings.planar != nullptr && item.planarReceiver) return std::nullopt;
    if (deferredActive) {
      if (item.material->pushConstantLayout() == MaterialPushConstantLayout::PbrDirectLit) {
        return InstancedPassVariant::DeferredOpaqueRecords;
      }
      return (prepared.localShadow.has_value() && item.material->isLitTextured())
                 ? InstancedPassVariant::DeferredPassthroughLocalShadow
                 : InstancedPassVariant::DeferredPassthrough;
    }
    const bool hasAo = prepared.ambientOcclusion.has_value() &&
                       i < prepared.ambientOcclusion->receivers.size() &&
                       prepared.ambientOcclusion->receivers[i].pipeline != nullptr;
    const bool hasLs = prepared.localShadow.has_value() && item.localShadowPipeline != nullptr;
    if (hasAo) return hasLs ? InstancedPassVariant::ForwardAoLocalShadow : InstancedPassVariant::ForwardAo;
    return hasLs ? InstancedPassVariant::ForwardLocalShadow : InstancedPassVariant::Forward;
  };

  std::uint32_t neededMainSlots = 0;
  std::uint32_t neededShadowSlots = 0;
  bool anySkinnedMain = false;
  bool anyMainPipeline = false;
  bool anySkinnedOpaqueShadow = false;
  bool anySkinnedMaskShadow = false;
  bool anyMaskPipeline = false;

  if (allowMainSkinning) {
    for (std::size_t i = 0; i < drawItems.size(); ++i) {
      if (variantForMain(i, drawItems[i]).has_value()) {
        ++neededMainSlots;
        anySkinnedMain = true;
      }
    }
    if (anySkinnedMain) {
      view.skinnedMainPipelinesByDrawItem.assign(drawItems.size(), nullptr);
      for (std::size_t i = 0; i < drawItems.size(); ++i) {
        const auto& item = drawItems[i];
        const auto variant = variantForMain(i, item);
        if (!variant) continue;
        const InstancedPipelineKey key{item.material, *variant, item.omitEnvironmentSpecular};
        auto it = view.skinnedMaterialPipelines.find(key);
        if (it == view.skinnedMaterialPipelines.end()) {
          auto built = buildInstancedMaterialPipeline(*item.material, *variant, item.omitEnvironmentSpecular, true);
          it = view.skinnedMaterialPipelines.emplace(key, std::move(built)).first;
        }
        view.skinnedMainPipelinesByDrawItem[i] = it->second.get();
        if (it->second != nullptr) anyMainPipeline = true;
      }
    }
  }

  rhi::Pipeline* shadowCastPipeline = nullptr;
  rhi::Pipeline* cascadeOpaquePipeline = nullptr;
  if (!shadowItems.empty()) {
    if (!hasCascades) {
      for (const auto& item : shadowItems) {
        if (item.skinBuffer == nullptr || isTransparentAlphaMode(item.material->alphaMode())) continue;
        ++neededShadowSlots;
        anySkinnedOpaqueShadow = true;
      }
      if (anySkinnedOpaqueShadow) shadowCastPipeline = ensureSkinnedShadowCastPipeline();
    } else {
      const auto& cascades = *bindings.directionalCascades;
      std::uint32_t perCascadeSlots = 0;
      for (std::size_t i = 0; i < shadowItems.size(); ++i) {
        const auto& item = shadowItems[i];
        if (item.skinBuffer == nullptr || isTransparentAlphaMode(item.material->alphaMode())) continue;
        const bool texturedMask =
            item.material->alphaMode() == MaterialAlphaMode::Mask &&
            i < cascades.maskPipelinesByDrawItem.size() && cascades.maskPipelinesByDrawItem[i] != nullptr &&
            item.material->sampledTexture() != nullptr && item.material->sampler() != nullptr;
        ++perCascadeSlots;
        if (texturedMask) {
          anySkinnedMaskShadow = true;
        } else {
          anySkinnedOpaqueShadow = true;
        }
      }
      neededShadowSlots = perCascadeSlots * 4U;
      if (anySkinnedOpaqueShadow) cascadeOpaquePipeline = ensureSkinnedCascadeOpaquePipeline();
      if (anySkinnedMaskShadow) {
        view.skinnedMaskShadowPipelinesByDrawItem.assign(shadowItems.size(), nullptr);
        for (std::size_t i = 0; i < shadowItems.size(); ++i) {
          const auto& item = shadowItems[i];
          if (item.skinBuffer == nullptr) continue;
          const bool texturedMask =
              item.material->alphaMode() == MaterialAlphaMode::Mask &&
              i < cascades.maskPipelinesByDrawItem.size() && cascades.maskPipelinesByDrawItem[i] != nullptr &&
              item.material->sampledTexture() != nullptr && item.material->sampler() != nullptr;
          if (!texturedMask) continue;
          view.skinnedMaskShadowPipelinesByDrawItem[i] =
              ensureInstancedMaskShadowPipeline(view.skinnedMaskShadowCasters, *item.material, true);
          if (view.skinnedMaskShadowPipelinesByDrawItem[i] != nullptr) anyMaskPipeline = true;
        }
      }
    }
  }

  const bool hasAnyPipeline =
      anyMainPipeline || shadowCastPipeline != nullptr || cascadeOpaquePipeline != nullptr || anyMaskPipeline;
  const std::uint32_t totalNeeded =
      (anyMainPipeline ? neededMainSlots : 0U) +
      ((shadowCastPipeline != nullptr || cascadeOpaquePipeline != nullptr || anyMaskPipeline) ? neededShadowSlots : 0U);
  if (!hasAnyPipeline || totalNeeded == 0) return std::nullopt;

  if (!view.skinnedInstanceBuffer || view.skinnedInstanceCapacity < totalNeeded) {
    std::uint32_t newCap = view.skinnedInstanceCapacity > 0 ? view.skinnedInstanceCapacity : 1024U;
    while (newCap < totalNeeded) newCap *= 2U;
    auto created = device_->createBuffer({
        .purpose = rhi::BufferPurpose::Vertex,
        .sizeBytes = static_cast<std::size_t>(newCap) * sizeof(SkinningInstanceRecord),
        .debugName = ATL_DEBUG_NAME("skinned_instance_transforms"),
    });
    if (created.isErr()) return std::nullopt;
    view.skinnedInstanceBuffer = std::move(created.value());
    view.skinnedInstanceCapacity = newCap;
  }

  return SkinningInput{
      .instanceBuffer = view.skinnedInstanceBuffer.get(),
      .maxInstances = view.skinnedInstanceCapacity,
      .jointPaletteBuffer = bindings.skinJointPaletteBuffer,
      .mainPipelinesByDrawItem = anySkinnedMain ? std::span<rhi::Pipeline* const>(view.skinnedMainPipelinesByDrawItem)
                                                : std::span<rhi::Pipeline* const>{},
      .shadowCastPipeline = shadowCastPipeline,
      .cascadeOpaquePipeline = cascadeOpaquePipeline,
      .cascadeMaskPipelinesByDrawItem =
          anySkinnedMaskShadow ? std::span<rhi::Pipeline* const>(view.skinnedMaskShadowPipelinesByDrawItem)
                               : std::span<rhi::Pipeline* const>{},
  };
}

}  // namespace atlantis::renderer
