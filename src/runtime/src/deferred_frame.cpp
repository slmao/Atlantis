#include <atlantis/runtime/runtime_application.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/texture.h>

#include "deferred_opaque_probe.h"

#include <algorithm>
#include <fstream>
#include <unordered_map>
#include <unordered_set>

namespace atlantis::runtime {
namespace {
constexpr std::uint64_t kSettledBudget = 72ULL * 1024 * 1024;

std::vector<std::uint32_t> readShader(const std::filesystem::path& path) {
  std::ifstream stream(path, std::ios::binary | std::ios::ate);
  if (!stream) return {};
  const auto size = stream.tellg();
  if (size <= 0 || size % 4 != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(size) / 4);
  stream.seekg(0);
  if (!stream.read(reinterpret_cast<char*>(words.data()), size)) return {};
  return words;
}
}

void RuntimeApplication::reportRenderPath(std::string_view view, rhi::Extent2D extent, RenderPath request,
                                           bool deferred, std::string_view reason, std::uint64_t bytes) {
  ATLANTIS_LOG_INFO("Render path view={} extent={}x{} requested={} effective={} reason={} extra_bytes={}",
      view, extent.width, extent.height, request == RenderPath::Deferred ? "deferred" : "forward",
      deferred ? "deferred" : "forward", reason, bytes);
}

std::string_view RuntimeApplication::deferredRefusal(const world::Camera& camera, rhi::Extent2D extent) const {
  if (extent.isZero() || std::uint64_t{extent.width} * extent.height > 1920 * 1080) return "extent";
  if (camera.screenSpaceDiffuseGi && camera.depthOfField.active()) return "effect-ssgi-dof";
  return "";
}

std::string_view RuntimeApplication::buildDeferredTargets(DeferredTargets& target, rhi::Extent2D extent,
    bool blend, unsigned lighting, std::uint64_t room, bool isolated, DeferredAoDepth ao) {
  const auto aoBudget = (ao == DeferredAoDepth::Filtered ? 22ULL : ao == DeferredAoDepth::Main ? 12ULL : 0ULL) * 1024 * 1024;
  rhi::AllocationLimit budget{isolated ? room : std::min(room, kSettledBudget + ordinaryDepthBytes_)};
  const auto charge = [&]() {
    target.imageBytes += budget.committedBytes;
    budget.maxBytes -= budget.committedBytes;
  };
  auto depth = device_->createTexture({.extent = extent, .sampled = true,
     .debugName = ATL_DEBUG_NAME("deferred_depth"), .allocation = &budget});
  if (depth.isErr()) {
    if (depth.error() == rhi::TextureCreateError::BudgetExceeded) return "budget";
    if (depth.error() == rhi::TextureCreateError::AllocationFailed) return "allocation-depth";
    return "sampled-depth";
  }
  target.depthBytes = budget.committedBytes;
  charge();
  target.depth = std::move(depth.value());

  constexpr std::array names{"opaque_surface", "opaque_shading", "opaque_payload", "deferred_blend_hdr"};
  for (std::size_t slot = 0; slot < (blend ? names.size() : target.records.size()); ++slot) {
    auto result = device_->createHdrColorTarget({
        .extent = extent, .debugName = ATL_DEBUG_NAME(names[slot]), .allocation = &budget});
    if (result.isErr()) {
      if (result.error() == rhi::HdrColorTargetCreateError::BudgetExceeded) return "budget";
      if (result.error() == rhi::HdrColorTargetCreateError::FormatFeaturesUnsupported) return "format";
      return "allocation";
    }
    charge();
    if (slot < target.records.size()) target.records[slot] = std::move(result.value());
    else target.blend = std::move(result.value());
  }
  auto sampler = device_->createSampler({});
  if (sampler.isErr()) return "allocation";
  target.sampler = std::move(sampler.value());

  if (ao != DeferredAoDepth::None) {
    const auto aoRoom = std::min<std::uint64_t>(aoBudget, room - target.imageBytes);
    const auto refusal = prepareAmbientOcclusionTargets(target.ao, extent, ao == DeferredAoDepth::Filtered, &aoRoom);
    target.imageBytes += target.ao.allocationBytes;
    if (!refusal.empty()) return refusal;
  }
  const auto fullscreen = [&](std::string name, bool resolve) -> std::unique_ptr<rhi::Pipeline> {
    const auto stem = deferredShaderDirectory_ / name;
    const auto vertex = readShader(stem.string() + ".vert.spv");
    const auto frag = readShader(stem.string() + ".frag.spv");
    if (vertex.empty() || frag.empty()) return {};
    auto pipeline = device_->createPipeline({
      .vertexShader = {vertex.data(), vertex.size()}, .fragmentShader = {frag.data(), frag.size()},
      .vertexInputLayout = {sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}},
      .colorFormat = rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = resolve ? sizeof(renderer::OpaqueProbeConstants) : 0U,
        .sampledTextureBindingCount = resolve ? 5 + 2 * (lighting & 1U) + (lighting >> 1) + (ao != DeferredAoDepth::None) : 1U,
      .hasCameraUniformBinding = resolve, .hasDepthAttachment = !resolve,
      .depthWriteEnabled = false, .depthTestEnabled = false,
      .isolatedBindingsOnly = isolated, .debugName = ATL_DEBUG_NAME(name)});
    return pipeline.isOk() ? std::move(pipeline.value()) : nullptr;
  };
  const auto resolveKey = lighting | (ao != DeferredAoDepth::None ? 4U : 0U);
  target.resolve = fullscreen("deferred_resolve_" + std::to_string(resolveKey), true);
  if (!target.resolve) return ao == DeferredAoDepth::None ? "variant-resolve" : "ao-variant";
  if (blend) {
    target.copy = fullscreen("deferred_copy", false);
    if (!target.copy) return "variant-copy";
  }
  return "";
}

std::string RuntimeApplication::deferredMaterialShader(const renderer::Material& material, bool pointReceiver) {
  using Layout = renderer::MaterialPushConstantLayout;
  const bool normal = material.normalMapTexture() != nullptr;
  std::string name;
  switch (material.pushConstantLayout()) {
    case Layout::PbrDirectLit: {
      const unsigned key = (normal ? 1U : 0U) | (material.metallicRoughnessMap() ? 2U : 0U) |
                           (material.occlusionMap() ? 4U : 0U);
      return "deferred_records_" + std::to_string(key) + ".frag.spv";
    }
    case Layout::ObjectToWorldOnly:
      if (material.isLitTextured()) {
        name = pointReceiver ? "local_shadow_lit_textured" : "lit_textured";
      } else {
        name = material.sampledTexture() ? "textured_quad" : "minimal_mesh";
      }
      break;
    case Layout::PbrClearcoat: name = "pbr_clearcoat_ibl"; break;
    case Layout::PbrSheen: name = "pbr_sheen_ibl"; break;
    case Layout::PbrAnisotropic: name = "pbr_anisotropic_ibl"; break;
  }
  return "deferred_passthrough_" + name + (normal ? "_normal_map.frag.spv" : ".frag.spv");
}

bool RuntimeApplication::restoreDeferredMaterials() {
  if (deferredLiveMaterials_.empty()) return true;
  for (auto* material : deferredLiveMaterials_) material->replacePipeline({}, false);
  for (auto* material : deferredLiveMaterials_) {
    std::uint32_t unused = 0;
    auto pipeline = makeSceneVariantPipeline(*material, false, false, unused);
    if (!pipeline) {
      ATLANTIS_LOG_ERROR("Cannot restore the Forward material pipeline table");
      return false;
    }
    material->replacePipeline(std::move(pipeline), false);
  }
  deferredLiveMaterials_.clear();
  return true;
}

bool RuntimeApplication::supportsDeferredGi(std::span<const renderer::DrawItem> items) {
  return std::ranges::any_of(items, [](const auto& item) {
    return item.material->alphaMode() != renderer::MaterialAlphaMode::Blend &&
           item.material->pushConstantLayout() == renderer::MaterialPushConstantLayout::PbrDirectLit;
  });
}

std::uint64_t RuntimeApplication::prepareDeferredGi(DeferredGiResources& target, rhi::Extent2D extent,
                                                    std::uint64_t room, bool ao, bool isolated) {
  const auto fullscreen = [&](std::string_view name, std::uint32_t bindings) -> std::unique_ptr<rhi::Pipeline> {
    const auto stem = deferredShaderDirectory_ / name;
    const auto vertex = readShader(stem.string() + ".vert.spv");
    const auto fragment = readShader(stem.string() + ".frag.spv");
    if (vertex.empty() || fragment.empty()) return {};
    auto pipeline = device_->createPipeline({
        .vertexShader = {vertex.data(), vertex.size()}, .fragmentShader = {fragment.data(), fragment.size()},
        .vertexInputLayout = {sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}},
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = sizeof(renderer::ScreenSpaceDiffuseGiConstants),
        .sampledTextureBindingCount = bindings, .hasCameraUniformBinding = true,
        .hasDepthAttachment = false, .depthWriteEnabled = false, .depthTestEnabled = false,
        .isolatedBindingsOnly = isolated, .debugName = ATL_DEBUG_NAME(name)});
    return pipeline.isOk() ? std::move(pipeline.value()) : nullptr;
  };
  target.tracePipeline = fullscreen("deferred_ssgi_trace", 4);
  target.compositionPipeline = fullscreen(ao ? "deferred_ssgi_compose_ao" : "deferred_ssgi_compose", ao ? 7 : 6);
  if (!target.tracePipeline || !target.compositionPipeline) {
    target = {};
    target.refusal = "ssgi-pipeline";
    return 0;
  }
  rhi::AllocationLimit budget{std::min(kDeferredGiBudget, room)};
  const auto create = [&](std::unique_ptr<rhi::HdrColorTarget>& owner,
                          rhi::Extent2D size, std::string_view name) -> std::string_view {
    auto result = device_->createHdrColorTarget({.extent = size, .debugName = ATL_DEBUG_NAME(name), .allocation = &budget});
    if (result.isErr())
      return result.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "ssgi-budget" : "ssgi-allocation";
    budget.maxBytes -= budget.committedBytes;
    target.bytes += budget.committedBytes;
    owner = std::move(result.value());
    return {};
  };
  auto refused = create(target.trace, {(extent.width + 1) / 2, (extent.height + 1) / 2},
                        "deferred_ssgi_half_radiance");
  if (refused.empty()) refused = create(target.composition, extent, "deferred_ssgi_composition");
  const auto peak = target.bytes;
  if (!refused.empty()) {
    target = {};
    target.refusal = refused;
  }
  return peak;
}

bool RuntimeApplication::prepareDeferredLive(const world::Camera& camera, rhi::Extent2D extent,
    std::span<const renderer::DrawItem> items, unsigned lighting, bool materialsAdded, bool missingLocalShadow,
    const CameraMatrices& matrices) {
  auto refusal = deferredRefusal(camera, extent);
  if (refusal.empty() && missingLocalShadow) refusal = "variant-point-shadow";
  if (refusal.empty() && deferredShaderDirectory_.empty()) refusal = "platform";
  bool blend = false;
  bool missingMaterial = false;
  for (const auto& item : items) {
    if (item.material->alphaMode() == renderer::MaterialAlphaMode::Blend) blend = true;
    else if (!item.material->deferredPipeline()) missingMaterial = true;
  }
  DeferredAoDepth ao = DeferredAoDepth::None;
  if (refusal.empty() && camera.ambientOcclusion && (lighting & 1U)) {
    classifyDeferredAo(deferredAoDraws_, items, matrices, (lighting & 2U) != 0,
                       camera.temporalAntialiasing ? extent : rhi::Extent2D{});
    ao = deferredAoDraws_.depthMode;
  }
  const bool wantsDof = camera.depthOfField.active();
  const bool wantsGi = camera.screenSpaceDiffuseGi;
  const DeferredKey key{extent, sceneGeneration_, blend, lighting, camera.ambientOcclusion, ao,
                        camera.temporalAntialiasing, wantsDof, wantsGi, refusal};
  const bool stateChanged = deferredKey_ != key;
  if (!stateChanged && !materialsAdded && (deferredLive_.resolve ? !missingMaterial : true))
    return deferredLive_.resolve != nullptr;

  deferredKey_ = key;
  // Presentation acquisition has settled work using the old frame resources.
  // Retire that view before reserving new record images for a changed key.
  if (planarReceiver_) planarResources_ = {};
  const auto oldBytes = deferredLiveBytes_;
  const bool wasDeferred = deferredLive_.resolve != nullptr;
  auto retainedDepthBytes = camera.temporalAntialiasing || wantsDof || wantsGi
      ? depthTexture_ && depthTexture_->isSampleable()
            ? std::max({ordinaryDepthBytes_, deferredLive_.depthBytes, deferredFallbackDepthBytes_})
            : ordinaryDepthBytes_
      : 0;
  liveAoDisposition_ = {};
  liveTemporalDisposition_ = {};
  liveDofDisposition_ = {};
  liveGiDisposition_ = {};
  deferredLive_.ao.retire();
  deferredLive_ = {};
  deferredLiveBytes_ = 0;
  if (wasDeferred && depthTexture_->isSampleable() && !((wantsDof || wantsGi) && refusal.empty())) {
    rhi::AllocationLimit receipt{kDeferredPeakBudget - oldBytes};
    auto ordinary = device_->createTexture({.extent = extent, .debugName = ATL_DEBUG_NAME("depth"),
                                            .allocation = &receipt});
    if (ordinary.isOk()) {
      ordinaryDepthBytes_ = receipt.committedBytes;
      depthTexture_ = std::move(ordinary.value());
      deferredFallbackDepthBytes_ = 0;
      if (camera.temporalAntialiasing || wantsDof || wantsGi) retainedDepthBytes = ordinaryDepthBytes_;
    } else {
      refusal = "allocation-depth-restore";
    }
  }
  if (!restoreDeferredMaterials()) {
    lifecycle_.markFailed();
    return false;
  }
  if (wasDeferred || refusal.empty()) {
    temporal_ = {};
    diffuseGi_ = {};
    diffuseGiDraws_.clear();
  }
  if (wasDeferred || wantsDof) depthOfField_ = {};
  if (refusal.empty()) {
    if (camera.ambientOcclusion || camera.temporalAntialiasing || wantsDof || wantsGi) ambientOcclusion_.retire();
    DeferredTargets candidate;
    const auto candidateRoom = kDeferredPeakBudget - std::min(retainedDepthBytes, kDeferredPeakBudget);
    refusal = buildDeferredTargets(candidate, extent, blend, lighting, candidateRoom, false, ao);
    TemporalResources candidateTemporal;
    if (refusal.empty() && camera.temporalAntialiasing) {
      const auto room = std::min(kDeferredTemporalBudget, candidateRoom - candidate.imageBytes);
      rhi::AllocationLimit budget{room};
      if (!prepareTemporalResources(candidateTemporal, candidate.depth, extent, false, &budget))
        refusal = candidateTemporal.refusal;
      ATLANTIS_LOG_INFO("Deferred TAA preparation history_peak_bytes={} reason={}", room - budget.maxBytes,
                        refusal.empty() ? "ready" : refusal);
    }
    DepthOfFieldResources candidateDof;
    const auto sharedBytes = candidate.imageBytes + candidateTemporal.historyBytes;
    auto preparationPeak = std::max(oldBytes, sharedBytes + retainedDepthBytes);
    if (refusal.empty() && wantsDof) {
      // The sampled candidate can also serve Forward during rollback.
      // Release the displaced depth before reserving the gather output.
      depthTexture_.reset();
      deferredFallbackDepthBytes_ = 0;
      const auto room = std::min(kDeferredDofBudget, kDeferredPeakBudget - sharedBytes);
      rhi::AllocationLimit budget{room};
      if (!prepareDepthOfField(candidateDof, candidate.depth, extent, camera.depthOfField, matrices,
                               items, true, false, &budget))
        refusal = candidateDof.refusal;
      preparationPeak = std::max(preparationPeak, sharedBytes + room - budget.maxBytes);
      ATLANTIS_LOG_INFO("Deferred DoF preparation dof_bytes={} peak_bytes={} reason={}",
                        room - budget.maxBytes, preparationPeak, refusal.empty() ? "ready" : refusal);
    }
    if (refusal.empty() && wantsGi) {
      if (supportsDeferredGi(items)) {
        // Drop the displaced D32 before reserving the two GI images. The
        // candidate keeps its main D32 even if only GI must be downgraded.
        depthTexture_.reset();
        deferredFallbackDepthBytes_ = 0;
        const auto giPeak = prepareDeferredGi(candidate.gi, extent, kDeferredExtendedPeakBudget - sharedBytes,
                                              ao != DeferredAoDepth::None, false);
        preparationPeak = std::max(preparationPeak, sharedBytes + giPeak);
        ATLANTIS_LOG_INFO("Deferred SSGI preparation gi_bytes={} peak_bytes={} reason={}", candidate.gi.bytes,
            preparationPeak, candidate.gi.refusal.empty() ? "ready" : candidate.gi.refusal);
      } else {
        candidate.gi.refusal = "ssgi-no-receiver";
      }
    }
    if (refusal.empty()) {
      const bool pointReceiver = (lighting & 2U) != 0;
      std::unordered_set<const renderer::Material*> distinct;
      std::unordered_map<std::string, std::vector<std::uint32_t>> fragments;
      std::vector<renderer::Material*> materials;
      std::vector<const std::vector<std::uint32_t>*> recipes;
      for (const auto& item : items) {
        const auto* material = item.material;
        if (material->alphaMode() == renderer::MaterialAlphaMode::Blend || !distinct.insert(material).second) continue;
        const auto name = deferredMaterialShader(*material, pointReceiver);
        auto [shader, added] = fragments.try_emplace(name);
        if (added) shader->second = readShader(deferredShaderDirectory_ / name);
        if (shader->second.empty()) {
          refusal = "variant-material";
          break;
        }
        materials.push_back(const_cast<renderer::Material*>(material));
        recipes.push_back(&shader->second);
      }
      if (refusal.empty()) {
        // The existing pool holds one persistent set per opaque material.
        // Install the recipes only after the candidate images and bytecode are ready.
        for (auto* material : materials) material->replacePipeline({}, false);
        deferredLiveMaterials_ = std::move(materials);
        for (std::size_t index = 0; index < recipes.size(); ++index) {
          auto* material = deferredLiveMaterials_[index];
          std::uint32_t unused = 0;
          auto pipeline = makeSceneVariantPipeline(*material, false, false, unused, nullptr, true, pointReceiver,
                                                   recipes[index]);
          if (!pipeline) {
            refusal = "variant-material";
            break;
          }
          material->replacePipeline(std::move(pipeline), true);
        }
        if (!refusal.empty() && !restoreDeferredMaterials()) {
          lifecycle_.markFailed();
          return false;
        }
      }
      if (refusal.empty()) {
        const auto grossBytes = sharedBytes + candidateDof.colorBytes + candidate.gi.bytes;
        deferredLiveBytes_ = grossBytes - std::min(ordinaryDepthBytes_, candidate.depthBytes);
        ATLANTIS_LOG_INFO("Deferred live allocations gross_bytes={} peak_bytes={} ordinary_depth_bytes={} sampled_depth_bytes={} opaque_sets={}",
            grossBytes, preparationPeak, ordinaryDepthBytes_,
            candidate.depthBytes, deferredLiveMaterials_.size());
        depthTexture_ = std::move(candidate.depth);
        deferredFallbackDepthBytes_ = 0;
        deferredLive_ = std::move(candidate);
        if (camera.temporalAntialiasing) temporal_ = std::move(candidateTemporal);
        if (wantsDof) depthOfField_ = std::move(candidateDof);
      }
    }
    if (!refusal.empty() && !depthTexture_) {
      deferredFallbackDepthBytes_ = candidate.depthBytes;
      depthTexture_ = std::move(candidate.depth);
    }
    if (!refusal.empty() && camera.ambientOcclusion) {
      ATLANTIS_LOG_INFO("Deferred AO candidate declined reason={} peak_bytes={} ao_bytes={}",
                        refusal, std::max(oldBytes, candidate.imageBytes), candidate.ao.allocationBytes);
    }
  }
  reportRenderPath("live", extent, RenderPath::Deferred, refusal.empty(),
                   refusal.empty() ? "admitted" : refusal, deferredLiveBytes_);
  return refusal.empty();
}

std::string_view RuntimeApplication::describeAo(bool requested, const renderer::AmbientOcclusionInput* input) {
  if (!requested) return "off";
  if (!input) return "inactive";
  return input->depth ? "filtered" : "main";
}

}  // namespace atlantis::runtime
