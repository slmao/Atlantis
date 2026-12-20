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
        .pushConstantSizeBytes = lit ? 64U : 112U,
        .sampledTextureBindingCount = atlasBinding,
        .depthWriteEnabled = !blend,
        .colorBlendMode = blend ? (lit ? rhi::ColorBlendMode::AlphaBlend : rhi::ColorBlendMode::PremultipliedAlpha)
                                : rhi::ColorBlendMode::Disabled,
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
    std::optional<std::uint64_t> allocationRoom) {
  resources.preparationPeak = resources.allocationBytes();
  const auto receiver = std::ranges::find_if(items, [](const auto& item) { return item.planarReceiver; });
  const auto view =
      receiver != items.end() && !receiver->omitEnvironmentSpecular
          ? makePlanarView(surface, receiver->objectToWorld, camera.view, camera.projection, camera.worldPosition,
                           extent.width, extent.height)
          : std::nullopt;
  if (!view) {
    const auto releasedBytes = resources.allocationBytes();
    resources = {};
    resources.preparationPeak = releasedBytes;
    resources.disposition = receiver == items.end() ? "receiver-ineligible" : "aperture-ineligible";
    return std::nullopt;
  }

  const rhi::Extent2D target{view->extent[0], view->extent[1]};
  const auto room = allocationRoom ? std::min(*allocationRoom, kPlanarContextBudget) : UINT64_MAX;
  if (allocationRoom && resources.refusedExtent == target && resources.refusedRoom == room &&
      resources.receiverMaterial == receiver->material) {
    return std::nullopt;
  }
  const auto decline = [&](std::string_view reason) -> std::optional<PlanarView> {
    const auto peak = resources.preparationPeak;
    resources = {};
    resources.disposition = reason;
    resources.preparationPeak = peak;
    resources.refusedExtent = target;
    resources.refusedRoom = room;
    resources.receiverMaterial = receiver->material;
    return std::nullopt;
  };

  if (!resources.receiverPipeline || resources.receiverMaterial != receiver->material) {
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
  for (const auto& item : items) {
    if (item.material->alphaMode() == MaterialAlphaMode::Blend) continue;
    if (const auto& bounds = item.mesh->localBounds();
        bounds && !overlapsPlanarFrustum(view->worldToClip, item.objectToWorld, bounds->minimum, bounds->maximum)) {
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
    reflected.planarProducerPipeline = pipeline.get();
  }
  resources.refusedExtent = {};
  resources.disposition = "active";
  return view;
}

PlanarReflectionInput SceneRenderPipeline::buildPlanarReflectionInput(PlanarResources& resources) noexcept {
  return {*resources.color, *resources.depth, *resources.reflectedCamera, *resources.receiverCamera,
          *resources.receiverPipeline, *resources.sampler, resources.binding, resources.reflectedItems};
}

std::optional<DepthOfFieldInput> SceneRenderPipeline::prepareDepthOfField(
    DepthOfFieldResources& resources, std::unique_ptr<rhi::Texture>& depth, rhi::Extent2D extent,
    const ViewDepthOfFieldSettings& lens, const ViewCameraState& camera, std::span<const DrawItem> items,
    bool existingBlendTarget, bool retainPreparedTargets, rhi::AllocationLimit* allocation) {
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
  const bool needsBlendTarget = !existingBlendTarget && std::ranges::any_of(items, [](const auto& item) {
    return item.material->alphaMode() == MaterialAlphaMode::Blend;
  });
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
    auto resolve = createFullscreenHdrPipeline("temporal_antialiasing/resolve", "taa_resolve", 3,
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
    const AmbientOcclusionInput* ao, bool localShadow, bool temporal, bool isolated, rhi::AllocationLimit* allocation) {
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
  bool blend = false;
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
    if (item.material->alphaMode() == MaterialAlphaMode::Blend) {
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
    if (item.material->alphaMode() == MaterialAlphaMode::Blend) continue;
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

AmbientOcclusionInput SceneRenderPipeline::ambientOcclusionInput(
    AmbientOcclusionResources& resources, const ViewCameraState& camera, rhi::Extent2D extent,
    std::span<const AmbientOcclusionReceiver> receivers, std::span<const std::uint32_t> casters,
    const ViewAmbientOcclusionSettings& params) {
  const auto& p = camera.projection;
  const AmbientOcclusionPassConstants constants{
      {{1.0f / p[0], 1.0f / p[5], p[10], p[14]}, {extent.width, extent.height}, {p[8], p[9]}},
      params.radius,
      params.intensity,
      params.maxRadiusPixels,
      0.0f,
  };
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
          .pushConstantSizeBytes = 112,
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

}  // namespace atlantis::renderer
