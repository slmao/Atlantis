#include "frame_capture.h"
#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/temporal_reprojection.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/mesh_artifact.h>

// Plan 0055 P1/P8 (ADR-0106 D5): the PNG encoder for captures. Static
// implementation (STB_IMAGE_WRITE_STATIC): every stb_image_write symbol has
// internal linkage in this translation unit, so it can never collide with
// another implementation TU linked into the same binary (the image-regression
// support library's png_codec.cpp, the asset cooker's).
#define STB_IMAGE_WRITE_STATIC
#define STB_IMAGE_WRITE_IMPLEMENTATION
#if defined(_MSC_VER)
// Third-party code, not warning-clean under /W4 /WX: suppressed for this
// include only, as tests/image_regression/support/png_codec.cpp does.
#pragma warning(push, 0)
#elif defined(__clang__)
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Weverything"
#endif
#include <stb_image_write.h>
#if defined(_MSC_VER)
#pragma warning(pop)
#elif defined(__clang__)
#pragma clang diagnostic pop
#endif

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/runtime/environment_realization.h>
#include <atlantis/runtime/material_realization.h>
#include <atlantis/runtime/runtime_application.h>
#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/runtime/scene_load.h>

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <optional>
#include <cstring>
#include <span>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#if defined(_WIN32)
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace atlantis::runtime {

namespace connection = atlantis::connection;
using atlantis::renderer::DrawItem;

namespace detail {

struct RenderLookResources {
  std::unique_ptr<rhi::Buffer> camera;
  std::unique_ptr<rhi::Buffer> shadowSpace;
  std::unique_ptr<rhi::ShadowMap> shadow;
  std::unique_ptr<rhi::ShadowMap> localShadow;
  std::unique_ptr<rhi::ShadowMap> cascadeShadow;
  std::uint32_t cascadeTileSize = 0;
  renderer::MaskShadowCasterCache maskShadowCasters;
  std::unique_ptr<rhi::Texture> depth;
  std::unique_ptr<rhi::HdrColorTarget> hdr;
  std::optional<renderer::BloomTargets> bloom;
  std::array<std::unique_ptr<rhi::Pipeline>, renderer::kBloomPipelineCount> bloomPipelines;
  std::unique_ptr<rhi::Buffer> readback;
  std::unique_ptr<rhi::OffscreenTarget> output;
  std::unique_ptr<rhi::RenderTarget> target;
  std::unique_ptr<rhi::Pipeline> diagnosticPipeline;
  std::unique_ptr<renderer::Material> substitutedMaterial;
  renderer::LocalShadowReceivers localShadowReceivers;
  renderer::PlanarResources planar;
  renderer::AmbientOcclusionResources ao;
  renderer::DepthOfFieldResources dof;
  std::unique_ptr<rhi::Texture> sampledDofDepth;
  renderer::SceneRenderView skinView;
#ifdef ATLANTIS_DEFERRED_FRAME
  renderer::DeferredTargets deferred;
  std::unique_ptr<rhi::Buffer> overlayCamera;
  std::unique_ptr<rhi::Buffer> overlayVertices;
  std::unique_ptr<rhi::Buffer> overlayIndices;
  std::unique_ptr<rhi::OffscreenTarget> overlayMask;
  std::unique_ptr<rhi::RenderTarget> overlayMaskTarget;
  std::unordered_map<const renderer::Material*, std::unique_ptr<renderer::Material>> captureMaterials;
#endif
};

struct CaptureVariant {
  ActiveCameraInput camera;
  FrameLightingData lighting;
  std::vector<DrawItem> items;
  std::vector<rhi::Pipeline*> pipelines;
  bool omitDirectionalShadowCasters = false;
  std::span<const DrawItem> originalShadowCasters{};
  std::vector<DrawItem> beforePlanarCulling{};
  float shadowDepthOffset = 0.0f;
  float shadowWidth = 16.0f;
  float shadowCascadeDistance = 0.0f;
  std::optional<FogData> fogOverride{};
  LocalLightSpotData spotData{};
  VegetationWindData windData{};
  std::optional<renderer::FrameWindParams> wind{};
  std::vector<rhi::Pipeline*> maskShadowPipelines{};
#ifdef ATLANTIS_DEFERRED_FRAME
  std::vector<const renderer::Material*> originalMaterials;
#endif
};

connection::FrameData toFrameData(const FrameLightingData& lighting, const CameraMatrices& camera,
                                  std::size_t drawItemCount, float exposureCompensationEv) {
  connection::FrameData data;
  for (std::uint32_t i = 0; i < lighting.directionalLightCount && i < 1; ++i) {
    const auto& gpu = lighting.directionalLights[i];
    data.directionalLights.push_back(connection::FrameDirectionalLight{
        {gpu.direction[0], gpu.direction[1], gpu.direction[2]}, {gpu.color[0], gpu.color[1], gpu.color[2]},
        gpu.intensity});
  }
  for (std::uint32_t i = 0; i < lighting.pointLightCount && i < kMaxPointLights; ++i) {
    const auto& gpu = lighting.pointLights[i];
    data.pointLights.push_back(connection::FramePointLight{{gpu.position[0], gpu.position[1], gpu.position[2]},
                                                           {gpu.color[0], gpu.color[1], gpu.color[2]},
                                                           gpu.intensity, gpu.range});
  }
  data.view = camera.view;
  data.projection = camera.projection;
  data.drawItemCount = drawItemCount;
  if (std::isfinite(exposureCompensationEv)) data.exposureCompensationEv = exposureCompensationEv;
  return data;
}

bool writePng(const std::string& path, std::uint32_t width, std::uint32_t height, std::span<const std::uint8_t> pixels,
              bool bgra) {
  std::vector<std::uint8_t> rgba(pixels.begin(), pixels.end());
  if (bgra) {
    for (std::size_t i = 0; i + 3 < rgba.size(); i += 4) std::swap(rgba[i], rgba[i + 2]);
  }
  for (std::size_t i = 3; i < rgba.size(); i += 4) rgba[i] = 0xFF;  // the swapchain's alpha is not meaningful
  const std::size_t cap = std::max<std::size_t>(rgba.size() * 2 + 65536, 4 * 1024 * 1024);
  const auto encoded = encodeCapturePng(width, height, rgba, cap);
  if (!encoded) return false;
  const std::filesystem::path target(std::u8string(path.begin(), path.end()));
  std::error_code ec;
  const auto nonce = std::chrono::steady_clock::now().time_since_epoch().count();
  std::filesystem::path tmp = target;
  tmp += ".tmp." + std::to_string(nonce);
  {
    std::ofstream stream(tmp, std::ios::binary | std::ios::trunc);
    if (!stream) return false;
    stream.write(reinterpret_cast<const char*>(encoded->data()), static_cast<std::streamsize>(encoded->size()));
    stream.flush();
    if (!stream) {
      stream.close();
      std::filesystem::remove(tmp, ec);
      return false;
    }
  }
  std::filesystem::rename(tmp, target, ec);
  if (ec) {
    std::error_code rmEc;
    std::filesystem::remove(tmp, rmEc);
    return false;
  }
  return true;
}

std::optional<std::vector<std::uint8_t>> encodeCapturePng(
    std::uint32_t width, std::uint32_t height, std::span<const std::uint8_t> rgba, std::size_t cap) {
  struct Sink {
    std::size_t cap;
    std::vector<std::uint8_t> bytes;
    bool overrun = false;
  } sink{cap, {}};
  const auto write = [](void* context, void* data, int size) {
    auto& s = *static_cast<Sink*>(context);
    const auto count = static_cast<std::size_t>(size);
    if (s.overrun || count > s.cap - s.bytes.size()) {
      s.overrun = true;
      return;
    }
    const auto* first = static_cast<const std::uint8_t*>(data);
    s.bytes.insert(s.bytes.end(), first, first + count);
  };
  if (stbi_write_png_to_func(write, &sink, static_cast<int>(width), static_cast<int>(height), 4,
                             rgba.data(), static_cast<int>(width) * 4) == 0 || sink.overrun) {
    return std::nullopt;
  }
  return std::move(sink.bytes);
}

}  // namespace detail

namespace {

bool recordLookReadback(rhi::CommandList& commands, rhi::RenderTarget& target, rhi::Buffer& readback) {
  render_graph::RenderGraphBuilder graph;
  const auto image = graph.declareResource("look-output");
  const auto copy = graph.declarePass("look-readback");
  graph.writes(copy, image, rhi::ResourceState::TransferSource);
  graph.setExecute(copy, [&](rhi::CommandList& cmd) { cmd.copyRenderTargetToBuffer(target, readback); });
  const auto compiled = graph.compile();
  if (compiled.isErr()) return false;
  const std::vector bindings{render_graph::ResourceBinding{
      .resource = compiled.value().resourceAt(0), .target = &target,
      .incomingState = rhi::ResourceState::TransferSource, .finalState = std::nullopt}};
  render_graph::execute(compiled.value(), bindings, commands);
  return commands.recordingValid();
}

std::FILE* openFresh(const std::string& path) {
#if defined(_WIN32)
  std::FILE* file = nullptr;
  return fopen_s(&file, path.c_str(), "wbx") == 0 ? file : nullptr;
#else
  return std::fopen(path.c_str(), "wbx");
#endif
}

bool saveLookPair(const std::array<std::string, 2>& paths,
                  const std::array<std::vector<std::uint8_t>, 2>& pngs) {
  std::FILE* first = openFresh(paths[0]);
  if (first == nullptr) return false;
  std::FILE* second = openFresh(paths[1]);
  const bool opened = second != nullptr;
  bool written = opened;
  if (opened) {
    written = std::fwrite(pngs[0].data(), 1, pngs[0].size(), first) == pngs[0].size() &&
              std::fwrite(pngs[1].data(), 1, pngs[1].size(), second) == pngs[1].size();
    if (std::fclose(second) != 0) written = false;
  }
  if (std::fclose(first) != 0) written = false;
  if (!written) {
    std::error_code ignored;
    std::filesystem::remove(paths[0], ignored);
    if (opened) std::filesystem::remove(paths[1], ignored);
  }
  return written;
}

template <std::size_t Count>
bool saveDiagnosticOutputs(const std::array<std::string, Count>& paths,
                           const std::array<std::vector<std::uint8_t>, Count>& pngs) {
#if defined(_WIN32)
  std::array<HANDLE, Count> files{};
  auto finish = [&](bool success) {
    for (HANDLE file : files) {
      if (file == nullptr) continue;
      if (!success) {
        // Retire the opened file itself. Until this handle closes, other
        // writers cannot replace it or change the name that was opened.
        FILE_DISPOSITION_INFO dispose{TRUE};
        if (!SetFileInformationByHandle(file, FileDispositionInfo, &dispose, sizeof(dispose))) {
          ATLANTIS_LOG_WARN("could not retire a partial material diagnostic output");
        }
      }
      if (!CloseHandle(file)) success = false;
    }
    return success;
  };
  for (std::size_t i = 0; i < paths.size(); ++i) {
    const auto path = std::filesystem::path(paths[i]);
    const HANDLE file = CreateFileW(path.c_str(), GENERIC_WRITE | DELETE, 0, nullptr, CREATE_NEW,
                                    FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return finish(false);
    files[i] = file;
  }
  for (std::size_t i = 0; i < files.size(); ++i) {
    // The encoded size cap is well below DWORD_MAX.
    DWORD written = 0;
    if (!WriteFile(files[i], pngs[i].data(), static_cast<DWORD>(pngs[i].size()), &written, nullptr) ||
        written != pngs[i].size() || !FlushFileBuffers(files[i])) return finish(false);
  }
  return finish(true);
#else
  (void)paths;
  (void)pngs;
  return false;  // Diagnostic shader captures are exposed only by the Windows executable.
#endif
}

std::optional<std::array<float, 16>> writeLookUniforms(
    detail::RenderLookResources& scratch, const CameraMatrices& camera, const FrameLightingData& lights,
    const ActiveCameraInput& input, const std::array<float, 36>* irradiance, float shadowDepthOffset,
    float shadowWidth, const DirectionalShadowCascadeData* cascadeData = nullptr,
    const FogData* fogOverride = nullptr, const LocalLightSpotData* spotData = nullptr,
    const VegetationWindData* windData = nullptr, const SkyAtmosphereData* skyData = nullptr) {
  auto* data = static_cast<std::byte*>(scratch.camera->mappedData());
  const auto position = extractCameraWorldPosition(input.worldMatrix);
  std::memcpy(data, &camera, sizeof(camera));
  std::memcpy(data + kCameraUniformLightingOffsetBytes, &lights, sizeof(lights));
  std::memcpy(data + kCameraUniformWorldPositionOffsetBytes, &position, sizeof(position));
  auto* sh = reinterpret_cast<float*>(data + kCameraUniformIrradianceShOffsetBytes);
  writeEnvironmentIrradianceSh(std::span<float, 36>(sh, 36), irradiance);
  CameraMatrices shadow{identityMatrix(), identityMatrix()};
  std::optional<std::array<float, 16>> shadowClip;
  if (lights.directionalLightCount != 0) {
    const auto& dir = lights.directionalLights[0].direction;
    shadow = computeShadowLightSpaceMatrices(Vec3{dir[0], dir[1], dir[2]}, shadowDepthOffset, shadowWidth);
    shadowClip = renderer::cameraViewProjection(shadow.view, shadow.projection);
  }
  std::memcpy(data + kCameraUniformLightSpaceOffsetBytes, &shadow, sizeof(shadow));
  std::memcpy(scratch.shadowSpace->mappedData(), &shadow, sizeof(shadow));
  const auto fog = fogOverride ? *fogOverride : extractFogData(input.camera.fog);
  const auto clusters = buildClusterLightData(lights, camera);
  std::memcpy(data + kCameraUniformFogOffsetBytes, &fog, sizeof(fog));
  std::memcpy(data + kCameraUniformClusterOffsetBytes, &clusters, sizeof(clusters));
  const DirectionalShadowCascadeData cascades = cascadeData ? *cascadeData : DirectionalShadowCascadeData{};
  std::memcpy(data + kCameraUniformShadowCascadeOffsetBytes, &cascades, sizeof(cascades));
  const LocalLightSpotData spots = spotData ? *spotData : LocalLightSpotData{};
  const VegetationWindData wind = windData ? *windData : VegetationWindData{};
  const SkyAtmosphereData sky = skyData ? *skyData : SkyAtmosphereData{};
  std::memcpy(data + kCameraUniformSpotOffsetBytes, &spots, sizeof(spots));
  std::memcpy(data + kCameraUniformWindOffsetBytes, &wind, sizeof(wind));
  std::memcpy(data + kCameraUniformSkyAtmosphereOffsetBytes, &sky, sizeof(sky));
  return shadowClip;
}

}  // namespace

std::optional<connection::RenderLookCaptureError> RuntimeApplication::checkCaptureAdmission(
    connection::RenderLookExtent size, std::uint64_t generation, std::span<const std::string> paths) const {
  using E = connection::RenderLookCaptureError;
  if (!size.valid()) return E::InvalidRequest;
  if (lifecycle_.state() != RuntimeLifecycleState::Running || !device_ || !lastSeenFormat_ || environmentData_)
    return E::Unavailable;
  if (incompleteRenderLook_) return E::Busy;
  if (generation != sceneGeneration()) return E::StaleProjection;
  if (std::ranges::any_of(paths, [](const std::string& path) {
        return path.size() > 2048 || path.find('\0') != std::string::npos || !std::filesystem::path(path).is_absolute();
      })) return E::InvalidRequest;
  std::vector<std::filesystem::path> checked;
  for (const auto& path : paths) {
    std::error_code ec;
    if (std::filesystem::exists(path, ec) || ec) return E::InvalidRequest;
    const auto canonical = std::filesystem::weakly_canonical(path, ec);
    if (ec || std::ranges::find(checked, canonical) != checked.end()) return E::InvalidRequest;
    checked.push_back(canonical);
  }
  return {};
}

std::optional<connection::RenderLookCaptureError> RuntimeApplication::captureNormalFrames(
    rhi::Extent2D extent, const CameraMatrices& camera, std::span<detail::CaptureVariant> variants,
    std::span<std::vector<std::uint8_t>> pngs, const BootstrapConfig& config,
    std::unique_ptr<renderer::Material> substitutedMaterial
#ifdef ATLANTIS_DEFERRED_FRAME
    , bool sceneScreenshot, const renderer::ViewportOverlayDrawList* screenshotOverlay,
    std::string_view captureForwardReason, std::uint64_t previousCapturePeak, bool skipDeferredGi, bool skipPlanar
#endif
    ) {
  using E = connection::RenderLookCaptureError;
  if (!renderPipeline_) return E::Unavailable;
  const auto bytes = static_cast<std::size_t>(extent.width) * extent.height * 4;
  auto* output = renderPipeline_->outputTransformPipelineFor(*lastSeenFormat_);
  if (!output || !fallbackMaterial_)
    return E::Unavailable;
  const bool wantsBloom = std::ranges::any_of(variants, [](const auto& variant) {
    return variant.camera.camera.bloom.strength > 0.0f;
  });
  auto scratch = std::make_shared<detail::RenderLookResources>();
  scratch->substitutedMaterial = std::move(substitutedMaterial);
  const auto temporalResolveNeeded = [&](const world::Camera& settings) {
#ifdef ATLANTIS_DEFERRED_FRAME
    if (sceneScreenshot) return false;
#endif
    return settings.temporalAntialiasing;
  };
#ifdef ATLANTIS_DEFERRED_FRAME
  const bool retainsExtendedPeak = liveView_.hasExtendedPeakResidency();
  auto peakBudget = retainsExtendedPeak ? renderer::kDeferredExtendedPeakBudget : renderer::kDeferredPeakBudget;
  const auto liveBytes = liveView_.liveDeferredOccupiedBytes();
  std::uint64_t remaining = peakBudget - std::min(liveBytes, peakBudget);
  rhi::AllocationLimit scratchLimit{remaining};
  auto* const limit = sceneScreenshot ? &scratchLimit : nullptr;
  const auto charge = [&] {
    remaining -= limit->committedBytes;
    limit->maxBytes = remaining;
  };
  const auto reserveExtendedPeak = [&] {
    remaining += renderer::kDeferredExtendedPeakBudget - peakBudget;
    peakBudget = renderer::kDeferredExtendedPeakBudget;
    scratchLimit.maxBytes = remaining;
  };
#endif
  if (std::ranges::any_of(variants, [](const auto& variant) { return variant.lighting.localShadowPointSlot != 0; })) {
    scratch->localShadow = renderPipeline_->createLocalShadowAtlas("point-shadow-capture-atlas");
    if (scratch->localShadow) {
      for (auto& variant : variants) {
        const auto light = toRendererLocalShadowLight(variant.lighting);
        if (light &&
            !renderPipeline_->prepareLocalShadowPipelines(liveView_, variant.items, *light,
                                                          &scratch->localShadowReceivers
#ifdef ATLANTIS_DEFERRED_FRAME
                                                          , sceneScreenshot
#endif
                                                          )) {
          scratch->localShadow.reset();
          break;
        }
      }
    }
    if (!scratch->localShadow) {
      renderPipeline_->logLocalShadowFallback(liveView_, sceneGeneration_);
      for (auto& variant : variants) variant.lighting.localShadowPointSlot = 0;
    }
  }
  if (std::ranges::any_of(variants, [](const auto& variant) {
        return variant.lighting.directionalLightCount != 0 && variant.shadowCascadeDistance > 0.0f;
      })) {
    auto [atlas, tileSize] = renderPipeline_->createDirectionalCascadeAtlas("directional-cascade-capture-atlas");
    scratch->cascadeShadow = std::move(atlas);
    scratch->cascadeTileSize = tileSize;
    if (scratch->cascadeShadow && scratch->cascadeTileSize > 0) {
      for (auto& variant : variants) {
        if (variant.lighting.directionalLightCount == 0 || variant.shadowCascadeDistance <= 0.0f) continue;
        const auto casters = variant.originalShadowCasters.empty() ? std::span<const DrawItem>(variant.items)
                                                                   : variant.originalShadowCasters;
        if (!renderPipeline_->prepareDirectionalCascadePipelines(scratch->maskShadowCasters, casters,
                                                                 variant.maskShadowPipelines)) {
          scratch->cascadeShadow.reset();
          scratch->cascadeTileSize = 0;
          break;
        }
      }
    }
    if (!scratch->cascadeShadow) {
      for (auto& variant : variants) {
        variant.shadowCascadeDistance = 0.0f;
        variant.maskShadowPipelines.clear();
      }
    }
  }
  if (wantsBloom && !renderPipeline_->hasBloomPipelines()) {
    auto localPipelines = createRenderLookBloomPipelines(config);
    if (!localPipelines) return E::Unavailable;
    scratch->bloomPipelines = std::move(*localPipelines);
  }
  const auto& bloomPipelines =
      scratch->bloomPipelines.front() ? scratch->bloomPipelines : renderPipeline_->bloomPipelines();
  const auto cullPrimaryForPlanar = [&](detail::CaptureVariant& variant) {
    variant.beforePlanarCulling = variant.items;
    const auto clip = cameraViewProjection(camera);
    std::erase_if(variant.items, [&](const auto& item) {
      const auto& bounds = item.mesh->localBounds();
      return !item.planarReceiver && bounds &&
          !overlapsPlanarFrustum(clip, item.objectToWorld, bounds->minimum, bounds->maximum);
    });
  };
#ifdef ATLANTIS_DEFERRED_FRAME
  std::string_view captureReason;
  renderer::DeferredAoDraws deferredAoDraws;
  std::optional<renderer::DepthOfFieldInput> deferredDof;
  std::optional<renderer::ProjectedDecalsInput> screenshotDecals;
  std::optional<renderer::WaterSurfacesInput> screenshotWater;
  std::string_view coldForwardDofRefusal;
  std::uint64_t peakObservedBytes = std::max(liveBytes, previousCapturePeak);
  const auto scratchFailure = [&](std::string_view reason) {
    if (sceneScreenshot && (variants.front().camera.camera.depthOfField.active() ||
                            variants.front().camera.camera.screenSpaceDiffuseGi || planarReceiver_))
      ATLANTIS_LOG_INFO("Deferred capture declined reason={} peak_bytes={} live_bytes={}",
                        reason, std::max(peakObservedBytes, peakBudget - remaining), liveBytes);
    return E::CaptureFailed;
  };
  if (sceneScreenshot) {
    ATLANTIS_CHECK(variants.size() == 1);
    // captureImage() already drained the device via waitIdle() before writing GPU skin palettes.
    auto uniform = device_->createBuffer({.purpose = rhi::BufferPurpose::Uniform, .sizeBytes = kCameraUniformBufferSizeBytes,
                                          .debugName = ATL_DEBUG_NAME("deferred_capture_camera"), .allocation = limit});
    if (uniform.isErr()) return scratchFailure("capture-camera");
    charge();
    auto shadowUniform = device_->createBuffer({.purpose = rhi::BufferPurpose::Uniform, .sizeBytes = sizeof(CameraMatrices),
                                                .debugName = ATL_DEBUG_NAME("deferred_capture_shadow_uniform"), .allocation = limit});
    if (shadowUniform.isErr()) return scratchFailure("capture-shadow-uniform");
    charge();
    auto shadow = device_->createShadowMap({.extent = {1024, 1024}, .debugName = ATL_DEBUG_NAME("deferred_capture_shadow"),
                                            .allocation = limit});
    if (shadow.isErr()) return scratchFailure("capture-shadow");
    charge();
    auto hdr = device_->createHdrColorTarget({.extent = extent, .debugName = ATL_DEBUG_NAME("deferred_capture_hdr"),
                                              .allocation = limit});
    if (hdr.isErr()) {
      if (variants.front().camera.camera.temporalAntialiasing &&
          !variants.front().camera.camera.depthOfField.active() &&
          !variants.front().camera.camera.screenSpaceDiffuseGi) {
        ATLANTIS_LOG_INFO("Deferred capture declined reason={} peak_bytes={} live_bytes={}",
            hdr.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "budget" : "allocation-hdr",
            std::max(peakObservedBytes, peakBudget - remaining), liveBytes);
      }
      return scratchFailure(hdr.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "budget" : "allocation-hdr");
    }
    charge();
    scratch->camera = std::move(uniform.value());
    scratch->shadowSpace = std::move(shadowUniform.value());
    scratch->shadow = std::move(shadow.value());
    scratch->hdr = std::move(hdr.value());
    if (wantsBloom) {
      auto bloom = renderer::createBloomTargets(*device_, extent, &remaining);
      if (bloom.isErr()) return E::CaptureFailed;
      scratch->bloom.emplace(std::move(bloom.value()));
      limit->maxBytes = remaining;
    }
    if (screenshotOverlay) {
      const auto buffer = [&](rhi::BufferPurpose purpose, std::size_t size) -> std::unique_ptr<rhi::Buffer> {
        auto result = device_->createBuffer({.purpose = purpose, .sizeBytes = std::max(size, std::size_t{64}),
                                             .indexType = rhi::IndexType::Uint32, .allocation = limit});
        if (result.isErr()) return {};
        charge();
        return std::move(result.value());
      };
      scratch->overlayCamera = buffer(rhi::BufferPurpose::Uniform, sizeof(CameraMatrices));
      scratch->overlayVertices = buffer(rhi::BufferPurpose::Vertex, renderer::viewportOverlayVertexBytes(*screenshotOverlay));
      scratch->overlayIndices = buffer(rhi::BufferPurpose::Index, renderer::viewportOverlayIndexBytes(*screenshotOverlay));
      auto mask = device_->createOffscreenTarget({.extent = extent, .format = rhi::Format::Rgba8Unorm,
          .sampled = true, .debugName = ATL_DEBUG_NAME("deferred_capture_selection_mask"), .allocation = limit});
      if (mask.isErr() || !scratch->overlayCamera || !scratch->overlayVertices || !scratch->overlayIndices)
        return E::CaptureFailed;
      charge();
      scratch->overlayMask = std::move(mask.value());
      auto target = scratch->overlayMask->acquireTarget();
      if (target.isErr()) return E::CaptureFailed;
      scratch->overlayMaskTarget = std::move(target.value());
    }
    auto& view = variants.front();
    // Keep all potential donors and shadow casters. Only camera draws need
    // isolated material bindings for this primary frustum.
    if (planarReceiver_ && !skipPlanar) cullPrimaryForPlanar(view);
    const auto viewEffects = toRendererEffects(view.camera.camera, nullptr, blackSkyBackground_);
    const auto viewCamState =
        toRendererCameraState(camera, view.camera.worldMatrix, extractCameraWorldPosition(view.camera.worldMatrix));
    captureReason =
        captureForwardReason.empty() ? renderer::SceneRenderPipeline::deferredRefusal(viewEffects, extent)
                                     : captureForwardReason;
    if (captureReason.empty()) {
      renderer::DeferredTargets candidate;
      const bool blend = vfxHost_.hasVisibleParticles() || std::ranges::any_of(view.items, [](const auto& item) {
        return renderer::isTransparentAlphaMode(item.material->alphaMode());
      });
      const unsigned key = (environmentLightingResources_ ? 1U : 0U) | (view.lighting.localShadowPointSlot ? 2U : 0U);
      if (view.camera.camera.ambientOcclusion && (key & 1U))
        renderPipeline_->classifyDeferredAo(deferredAoDraws, view.items, viewCamState, (key & 2U) != 0);
      captureReason = renderPipeline_->buildDeferredTargets(candidate, extent, blend, key, remaining, true,
                                                            deferredAoDraws.depthMode, liveView_.ordinaryDepthBytes);
      peakObservedBytes = std::max(peakObservedBytes, peakBudget - remaining + candidate.imageBytes);
      if (captureReason.empty() && view.camera.camera.depthOfField.active()) {
        const auto room = std::min(renderer::kDeferredDofBudget, remaining - candidate.imageBytes);
        rhi::AllocationLimit budget{room};
        const auto prepared = renderPipeline_->prepareDepthOfField(
            scratch->dof, candidate.depth, extent, viewEffects.depthOfField, viewCamState, view.items, true, false,
            &budget);
        peakObservedBytes = std::max(peakObservedBytes, peakBudget - remaining + candidate.imageBytes + room - budget.maxBytes);
        if (prepared) {
          deferredDof.emplace(*prepared);
          candidate.imageBytes += scratch->dof.colorBytes;
        } else {
          captureReason = scratch->dof.refusal;
          scratch->dof = {};
        }
      }
      if (captureReason.empty() && view.camera.camera.screenSpaceDiffuseGi) {
        if (skipDeferredGi || !renderer::SceneRenderPipeline::supportsDeferredGi(view.items)) {
          candidate.gi.refusal = skipDeferredGi ? "ssgi-capture-bindings" : "ssgi-no-receiver";
        } else {
          const auto occupied = peakBudget - remaining + candidate.imageBytes;
          const auto giPeak = renderPipeline_->prepareDeferredGi(
              candidate.gi, extent, renderer::kDeferredExtendedPeakBudget - occupied,
              deferredAoDraws.depthMode != renderer::DeferredAoDepth::None, true);
          peakObservedBytes = std::max(peakObservedBytes, occupied + giPeak);
          if (candidate.gi.trace[0]) {
            reserveExtendedPeak();
            candidate.imageBytes += candidate.gi.bytes;
          }
        }
      }
      if (captureReason.empty()) scratch->deferred = std::move(candidate);
    }
  }
  const auto restoreCaptureMaterials = [](detail::CaptureVariant& variant) {
    if (variant.originalMaterials.empty()) return;
    for (std::size_t i = 0; i < variant.items.size(); ++i)
      variant.items[i].material = variant.originalMaterials[i];
    variant.originalMaterials.clear();
  };
  const auto restoreCaptureItems = [&](detail::CaptureVariant& variant) {
    restoreCaptureMaterials(variant);
    if (!variant.beforePlanarCulling.empty())
      variant.items = std::exchange(variant.beforePlanarCulling, {});
  };
  const auto assignCaptureMaterials = [&](detail::CaptureVariant& variant, bool deferred) {
    if (!deferred && liveView_.deferredLiveMaterials.empty()) return true;
    variant.originalMaterials.reserve(variant.items.size());
    for (const auto& item : variant.items) variant.originalMaterials.push_back(item.material);
    for (auto& item : variant.items) {
      const auto& material = *item.material;
      const bool localShadow = variant.lighting.localShadowPointSlot != 0;
      const bool compatibleLit = !deferred || !material.isLitTextured() ||
          (liveView_.deferredKey && ((liveView_.deferredKey->lighting & 2U) != 0) == localShadow);
      if (renderer::isTransparentAlphaMode(material.alphaMode()) ||
          (material.deferredPipeline() == deferred && compatibleLit)) continue;
      auto [entry, inserted] = scratch->captureMaterials.try_emplace(&material);
      if (inserted) {
        std::uint32_t unused = 0;
        auto pipeline = renderPipeline_->buildMaterialVariantPipeline(
            material,
            renderer::MaterialVariantRequest{.isolated = true, .deferred = deferred,
                                             .deferredPointReceiver = localShadow},
            unused);
        if (!pipeline) return false;
        entry->second = std::make_unique<renderer::Material>(std::move(pipeline), material.pushConstantLayout(),
          material.sampledTexture(), material.sampler(), material.baseColorFactor(), material.metallicFactor(),
          material.roughnessFactor(), material.environmentBinding(), material.normalMapTexture(),
          material.clearcoatFactor(), material.clearcoatRoughness(), material.sheenColor(),
          material.sheenRoughness(), material.anisotropyFactor(), material.anisotropyRotation(),
          material.emissiveFactor(), material.alphaMode(), material.alphaCutoff(), material.emissiveTexture(),
          material.metallicRoughnessMap(), material.occlusionMap(), material.mirrorBackfaceNormal());
        if (material.isLitTextured()) entry->second->setLitTextured();
      }
      if (!entry->second) return false;
      item.material = entry->second.get();
    }
    return true;
  };
  if (sceneScreenshot) {
    auto& variant = variants.front();
    if (scratch->deferred.resolve && !assignCaptureMaterials(variant, true)) {
      restoreCaptureMaterials(variant);
      scratch->captureMaterials.clear();
      deferredDof.reset();
      scratch->dof = {};
      scratch->deferred.retire();
      if (!retainsExtendedPeak && peakBudget == renderer::kDeferredExtendedPeakBudget) {
        remaining -= peakBudget - renderer::kDeferredPeakBudget;
        peakBudget = renderer::kDeferredPeakBudget;
        scratchLimit.maxBytes = remaining;
      }
      captureReason = "variant-material";
    }
    if (scratch->deferred.resolve) {
      remaining -= scratch->deferred.imageBytes;
      limit->maxBytes = remaining;
    } else if (!assignCaptureMaterials(variant, false)) {
      return E::CaptureFailed;
    }
    const auto& cameraSettings = variant.camera.camera;
    const bool coldForwardDof = !scratch->deferred.resolve && cameraSettings.depthOfField.active() &&
        !cameraSettings.screenSpaceDiffuseGi;
    if (coldForwardDof) {
      auto depth = device_->createTexture({.extent = extent, .sampled = true,
          .debugName = ATL_DEBUG_NAME("deferred_capture_forward_dof_depth"), .allocation = limit});
      if (depth.isOk()) {
        charge();
        scratch->depth = std::move(depth.value());
      } else {
        coldForwardDofRefusal = depth.error() == rhi::TextureCreateError::BudgetExceeded ? "dof-budget" : "dof-depth";
      }
    }
    if (!scratch->deferred.resolve && !scratch->depth &&
        (coldForwardDof || (cameraSettings.ambientOcclusion && !temporalResolveNeeded(cameraSettings) &&
                           !cameraSettings.screenSpaceDiffuseGi && !cameraSettings.depthOfField.active()))) {
      auto depth = device_->createTexture({.extent = extent, .debugName = ATL_DEBUG_NAME("deferred_capture_forward_depth"),
                                          .allocation = limit});
      if (depth.isErr()) return scratchFailure(depth.error() == rhi::TextureCreateError::BudgetExceeded ? "budget" : "capture-depth");
      charge();
      scratch->depth = std::move(depth.value());
    }
  } else {
    for (auto& variant : variants)
      if (!assignCaptureMaterials(variant, false)) return E::CaptureFailed;
  }
#endif
  std::optional<renderer::PlanarView> planarView;
  // Legacy Forward diagnostic captures select donors before applying the
  // same conservative primary cull.
  if (!variants.empty() && planarReceiver_
#ifdef ATLANTIS_DEFERRED_FRAME
      && !sceneScreenshot
#endif
      ) {
    const auto frontCam = toRendererCameraState(
        camera, variants.front().camera.worldMatrix, extractCameraWorldPosition(variants.front().camera.worldMatrix));
    planarView = renderPipeline_->preparePlanarReflection(
        scratch->planar, toRendererPlanarSurface(planarReceiver_->surface), variants.front().items, frontCam, extent,
        true);
  }
  struct PreparedAmbientOcclusion {
    renderer::AmbientOcclusionDraws draws;
    std::optional<renderer::AmbientOcclusionInput> input;
  };
  std::vector<PreparedAmbientOcclusion> preparedAo;
  struct PreparedDiffuseGi {
    renderer::DiffuseGiResources resources;
    std::vector<rhi::Pipeline*> draws;
    std::optional<renderer::ScreenSpaceDiffuseGiInput> input;
  };
  std::vector<PreparedDiffuseGi> preparedGi;
  struct PreparedSkinning {
    std::optional<renderer::SkinningInput> input;
    std::vector<rhi::Pipeline*> mainPipelines;
    std::vector<rhi::Pipeline*> maskPipelines;
  };
  std::vector<PreparedSkinning> preparedSkinning(variants.size());
  struct PreparedInstancing {
    std::optional<renderer::InstancingInput> input;
    std::vector<rhi::Pipeline*> mainPipelines;
    std::vector<rhi::Pipeline*> maskPipelines;
  };
  std::vector<PreparedInstancing> preparedInstancing(variants.size());
  if (std::ranges::any_of(variants, [](const auto& variant) { return variant.camera.camera.screenSpaceDiffuseGi; }))
    preparedGi.resize(variants.size());
  renderer::TemporalResources captureTemporal;
  auto& captureTemporalDepth = scratch->sampledDofDepth;
  std::vector<std::optional<renderer::DepthOfFieldInput>> preparedDof;
  if (std::ranges::any_of(variants, [](const auto& variant) { return variant.camera.camera.depthOfField.active(); })) {
    preparedDof.resize(variants.size());
  }
#ifdef ATLANTIS_DEFERRED_FRAME
  const bool screenshotAlreadyWaitedIdle = sceneScreenshot;
#else
  constexpr bool screenshotAlreadyWaitedIdle = false;
#endif
  if (std::ranges::any_of(variants, [](const auto& variant) { return variant.camera.camera.ambientOcclusion; })) {
    if (!screenshotAlreadyWaitedIdle && device_->waitIdle().isErr()) return E::CaptureFailed;
    preparedAo.resize(variants.size());
  }
  std::optional<renderer::VfxRenderInput> captureLookVfx;
  for (auto& variant : variants) {
    if (planarView) cullPrimaryForPlanar(variant);
    const auto variantCam = toRendererCameraState(
        camera, variant.camera.worldMatrix, extractCameraWorldPosition(variant.camera.worldMatrix));
    const auto variantEffects = toRendererEffects(variant.camera.camera, nullptr, blackSkyBackground_);
    std::unordered_set<rhi::Pipeline*> distinct;
    const auto add = [&](rhi::Pipeline* p) {
      if (p && distinct.insert(p).second) variant.pipelines.push_back(p);
    };
    const bool lensActive = variant.camera.camera.lens.active();
    const auto lookLut = prepareLookLutOutput(*lastSeenFormat_, variant.camera.camera);
    const ColorGradingSettings& cg = lightHost_.colorGrading();
    const renderer::ViewColorGradingSettings viewCg{
        .toneMapOperator = static_cast<renderer::ToneMapOperator>(cg.toneMapOperator),
        .exposureBiasEv = cg.exposureBiasEv,
        .contrast = cg.contrast,
        .saturation = cg.saturation,
        .temperature = cg.temperature,
        .tint = cg.tint,
        .agxPunchy = cg.agxPunchy,
        .liftRgb = cg.liftRgb,
        .gammaRgb = cg.gammaRgb,
        .gainRgb = cg.gainRgb,
    };
    const auto filmic =
        viewCg.active()
            ? renderPipeline_->prepareFilmicOutput(*lastSeenFormat_, viewCg, variant.camera.camera.shadowGrade.active(),
                                                   lookLut.has_value(), lensActive)
            : std::nullopt;
    if (filmic) {
      add(&filmic->pipeline);
    } else if (lookLut) {
      add(&lookLut->pipeline);
    } else if (variant.camera.camera.shadowGrade.active()) {
      const auto graded =
          renderPipeline_->prepareShadowGradeOutput(*lastSeenFormat_, variantEffects.shadowGrade, lensActive);
      if (!graded) return E::CaptureFailed;
      add(graded->pipeline);
    } else if (lensActive) {
      add(renderPipeline_->prepareLensOutputPipeline(*lastSeenFormat_));
    } else {
      add(output);
    }
    add(&renderPipeline_->shadowCastPipeline());
    add(renderPipeline_->skyPipeline());
    const bool temporalReady = temporalResolveNeeded(variant.camera.camera) &&
        renderPipeline_->prepareTemporalResources(captureTemporal, captureTemporalDepth,
          extent, vfxHost_.hasVisibleParticles() || std::ranges::any_of(variant.items, [](const auto& item) {
            return renderer::isTransparentAlphaMode(item.material->alphaMode());
          }));
    if (temporalReady) {
      add(renderPipeline_->temporalResolvePipeline());
      if (captureTemporal.composition) add(renderPipeline_->temporalCompositePipeline());
    }
    if (variant.lighting.localShadowPointSlot) add(renderPipeline_->localShadowCaster());
    if (scratch->cascadeShadow && variant.lighting.directionalLightCount != 0 && variant.shadowCascadeDistance > 0.0f) {
      add(renderPipeline_->localShadowCaster());
      for (rhi::Pipeline* maskPipeline : variant.maskShadowPipelines) add(maskPipeline);
    }
    PreparedAmbientOcclusion* ao = nullptr;
    if (variant.camera.camera.ambientOcclusion) {
      auto& prepared = preparedAo[static_cast<std::size_t>(&variant - variants.data())];
#ifdef ATLANTIS_DEFERRED_FRAME
      if (scratch->deferred.resolve) {
        if (scratch->deferred.ao.halfImage)
          prepared.input.emplace(renderPipeline_->ambientOcclusionInput(
              scratch->deferred.ao, variantCam, extent, {}, deferredAoDraws.depthCasters,
              variantEffects.ambientOcclusionParams));
      } else {
        const auto input = renderPipeline_->prepareAmbientOcclusion(
            scratch->ao, prepared.draws, variant.items, variantCam, extent,
            variant.lighting.localShadowPointSlot != 0, true, sceneScreenshot ? &remaining : nullptr,
            variantEffects.ambientOcclusionParams);
        if (input) prepared.input.emplace(*input);
        if (sceneScreenshot) {
          peakObservedBytes = std::max(peakObservedBytes, peakBudget - remaining + scratch->ao.allocationBytes);
          if (prepared.input) remaining -= scratch->ao.allocationBytes;
          limit->maxBytes = remaining;
        }
      }
#else
      const auto input = renderPipeline_->prepareAmbientOcclusion(
          scratch->ao, prepared.draws, variant.items, variantCam, extent,
          variant.lighting.localShadowPointSlot != 0, true, nullptr, variantEffects.ambientOcclusionParams);
      if (input) prepared.input.emplace(*input);
#endif
      if (prepared.input) {
        ao = &prepared;
        add(prepared.input->cameraDepth);
        add(&prepared.input->evaluate);
        add(&prepared.input->resolve);
      }
    }
    if (variant.camera.camera.depthOfField.active()) {
      const auto index = static_cast<std::size_t>(&variant - variants.data());
      auto& dof = preparedDof[index];
#ifdef ATLANTIS_DEFERRED_FRAME
      if (deferredDof) {
        dof.emplace(*deferredDof);
      } else if (sceneScreenshot) {
        if (coldForwardDofRefusal.empty()) {
          const bool cold = !variant.camera.camera.screenSpaceDiffuseGi;
          auto& depth = cold ? scratch->depth : captureTemporalDepth;
          rhi::AllocationLimit budget{remaining};
          const auto prepared = renderPipeline_->prepareDepthOfField(
              scratch->dof, depth, extent, variantEffects.depthOfField, variantCam, variant.items,
              temporalReady && captureTemporal.composition, false, &budget);
          peakObservedBytes = std::max(peakObservedBytes, peakBudget - budget.maxBytes);
          if (prepared) {
            remaining = budget.maxBytes;
            limit->maxBytes = remaining;
            dof.emplace(*prepared);
          } else {
            coldForwardDofRefusal = scratch->dof.refusal;
          }
        }
      } else
#endif
      {
        // Serial diagnostic variants share their prepared targets.
        const auto prepared = renderPipeline_->prepareDepthOfField(
            scratch->dof, captureTemporalDepth, extent, variantEffects.depthOfField, variantCam, variant.items,
            temporalReady && captureTemporal.composition, true);
        if (prepared) dof.emplace(*prepared);
      }
      if (dof) {
        add(&dof->gather);
        add(dof->copy);
      }
    }
    PreparedDiffuseGi* gi = nullptr;
    if (variant.camera.camera.screenSpaceDiffuseGi
#ifdef ATLANTIS_DEFERRED_FRAME
        && !scratch->deferred.resolve
#endif
        ) {
      auto& prepared = preparedGi[static_cast<std::size_t>(&variant - variants.data())];
      rhi::AllocationLimit* giLimit = nullptr;
#ifdef ATLANTIS_DEFERRED_FRAME
      const auto withoutGi = peakBudget - remaining;
      rhi::AllocationLimit giBudget{renderer::kDeferredExtendedPeakBudget - withoutGi};
      if (sceneScreenshot) giLimit = &giBudget;
#endif
      auto input = renderPipeline_->prepareDiffuseGi(
          prepared.resources, prepared.draws, captureTemporalDepth, variant.items, variantCam, extent,
          ao ? &*ao->input : nullptr, variant.lighting.localShadowPointSlot != 0, temporalReady, true, giLimit);
#ifdef ATLANTIS_DEFERRED_FRAME
      if (giLimit) {
        peakObservedBytes = std::max(peakObservedBytes, renderer::kDeferredExtendedPeakBudget - giBudget.maxBytes);
        if (input) {
          reserveExtendedPeak();
          remaining = scratchLimit.maxBytes = giBudget.maxBytes;
        }
      }
#endif
      if (input) {
        prepared.input.emplace(*input);
        gi = &prepared;
        add(&input->tracePipeline);
        add(&input->compositionPipeline);
        add(input->skyPipeline);
      }
    }
    for (std::size_t index = 0; index < variant.items.size(); ++index) {
      const auto& item = variant.items[index];
      if (gi && !renderer::isTransparentAlphaMode(item.material->alphaMode())) {
        add(gi->draws[index]);
        continue;
      }
      auto* material = &item.material->pipeline();
#ifdef ATLANTIS_DEFERRED_FRAME
      if (scratch->deferred.resolve && !renderer::isTransparentAlphaMode(item.material->alphaMode())) {
        add(material);
        continue;
      }
#endif
      const auto receiver = ao && !ao->draws.receivers.empty() ? ao->draws.receivers[index].pipeline : nullptr;
      add(receiver ? receiver : variant.lighting.localShadowPointSlot && item.localShadowPipeline
          ? item.localShadowPipeline : material);
    }
#ifdef ATLANTIS_DEFERRED_FRAME
    if (sceneScreenshot && planarReceiver_) {
      // Keep mandatory depth and earlier admitted effects ahead of optional mirror scratch.
      if (!scratch->deferred.resolve && !scratch->depth && !gi &&
          !(captureTemporalDepth && !preparedDof.empty() && preparedDof.front())) {
        auto depth = device_->createTexture({.extent = extent, .debugName = ATL_DEBUG_NAME("deferred_capture_forward_depth"),
                                            .allocation = limit});
        if (depth.isErr())
          return scratchFailure(depth.error() == rhi::TextureCreateError::BudgetExceeded ? "budget" : "capture-depth");
        charge();
        scratch->depth = std::move(depth.value());
      }
      const auto occupied = peakBudget - remaining;
      if (skipPlanar) {
        scratch->planar.disposition = "variant-capture-bindings";
      } else {
        planarView = renderPipeline_->preparePlanarReflection(
            scratch->planar, toRendererPlanarSurface(planarReceiver_->surface), variant.beforePlanarCulling,
            variantCam, extent, true, true, renderer::kDeferredExtendedPeakBudget - occupied);
        peakObservedBytes = std::max(peakObservedBytes, occupied + scratch->planar.preparationPeak);
        if (planarView) {
          reserveExtendedPeak();
          remaining -= scratch->planar.allocationBytes();
          limit->maxBytes = remaining;
        }
      }
      renderer::SceneRenderPipeline::reportPlanarPath(
          "capture", scratch->deferred.resolve != nullptr, planarView.has_value(), scratch->planar, occupied);
    }
#endif
    if (planarView) {
      if (std::ranges::any_of(variant.items, [](const auto& item) { return item.planarReceiver && !item.omitEnvironmentSpecular; }))
        add(scratch->planar.receiverPipeline.get());
      for (const auto& item : scratch->planar.reflectedItems) add(item.planarProducerPipeline);
    }
    if (variant.camera.camera.bloom.strength > 0.0f)
      for (const auto& p : bloomPipelines) add(p.get());
#ifdef ATLANTIS_DEFERRED_FRAME
    add(scratch->deferred.resolve.get());
    add(scratch->deferred.copy.get());
    add(scratch->deferred.gi.tracePipeline.get());
    add(scratch->deferred.gi.compositionPipeline.get());
    if (screenshotOverlay) {
      add(viewportOverlayTestedPipeline_.get());
      add(viewportOverlayOnTopPipeline_.get());
      add(selectionMaskPipeline_.get());
      add(selectionOutlinePipeline_.get());
    }
    if (sceneScreenshot && (decalHost_.hasDecals() || waterHost_.hasWaterSurfaces())) {
      const bool hasTransparentDraw = std::ranges::any_of(variant.items, [](const DrawItem& item) {
        return renderer::isTransparentAlphaMode(item.material->alphaMode());
      });
      const bool needLateBlend = (scratch->deferred.resolve == nullptr) && hasTransparentDraw &&
                                 !temporalResolveNeeded(variant.camera.camera) &&
                                 !variant.camera.camera.depthOfField.active();
      const auto clip = renderer::cameraViewProjection(camera.view, camera.projection);
      if (waterHost_.hasWaterSurfaces()) {
        if (auto w = waterHost_.prepareForFrame(*device_, extent, camera.view, camera.projection, clip, needLateBlend,
                                                nullptr, {}, lightHost_.surfaceRealism().waterRainIntensity)) {
          screenshotWater.emplace(*w);
        }
        if (screenshotWater) {
          add(&screenshotWater->copyPipeline);
          add(screenshotWater->blendCopyPipeline);
          add(&screenshotWater->waterPipeline);
        }
      }
      if (decalHost_.hasDecals()) {
        const bool decalBlendCont = needLateBlend && !screenshotWater.has_value();
        if (auto d = decalHost_.prepareForFrame(*device_, extent, camera.view, camera.projection, clip, decalBlendCont)) {
          screenshotDecals.emplace(*d);
        }
        if (screenshotDecals) {
          add(&screenshotDecals->copyPipeline);
          add(screenshotDecals->blendCopyPipeline);
          for (const auto& batch : screenshotDecals->batches) {
            add(batch.pipeline ? batch.pipeline
                               : (batch.blendMode == renderer::DecalBlendMode::Additive
                                      ? &screenshotDecals->additivePipeline
                                      : &screenshotDecals->alphaPipeline));
          }
        }
      }
    }
#endif
    syncAttachedVfxInstances();
    if (vfxHost_.hasVisibleParticles()) {
      const auto clip = renderer::cameraViewProjection(camera.view, camera.projection);
      const auto vfxClip =
          temporalReady ? renderer::temporalFrustumClip(clip, static_cast<float>(extent.width),
                                                        static_cast<float>(extent.height))
                        : clip;
#ifdef ATLANTIS_DEFERRED_FRAME
      const bool depthWillBeSampleable =
          sceneScreenshot ? (scratch->deferred.depth ? scratch->deferred.depth->isSampleable() : vfxHost_.needsSampleableDepth())
                          : (captureTemporalDepth != nullptr);
      const bool vfxProbeGi = sceneScreenshot && scratch->deferred.probeWorld.ready();
#else
      const bool depthWillBeSampleable = (captureTemporalDepth != nullptr);
      const bool vfxProbeGi = false;
#endif
      if (auto v = vfxHost_.prepareForFrame(*device_, variantCam.worldPosition, vfxClip, extent, depthWillBeSampleable,
                                            nullptr, vfxProbeGi)) {
        captureLookVfx.emplace(*v);
        add(&v->blendPipeline);
        add(&v->additivePipeline);
        add(v->blendGiPipeline);
        add(v->additiveGiPipeline);
        add(v->softCopyPipeline);
        add(v->softBlendPipeline);
        add(v->softAdditivePipeline);
        add(v->softBlendGiPipeline);
        add(v->softAdditiveGiPipeline);
        add(v->gpuCopyPipeline);
        add(v->gpuBlendPipeline);
        add(v->gpuAdditivePipeline);
        add(v->gpuBlendGiPipeline);
        add(v->gpuAdditiveGiPipeline);
        for (const auto& b : v->blendParticles) { add(b.pipeline); add(b.giPipeline); }
        for (const auto& b : v->additiveBatches) { add(b.pipeline); add(b.giPipeline); }
        for (const auto& b : v->softBlendParticles) { add(b.pipeline); add(b.giPipeline); }
        for (const auto& b : v->softAdditiveBatches) { add(b.pipeline); add(b.giPipeline); }
        for (const auto& b : v->blendRibbonBatches) { add(b.pipeline); add(b.giPipeline); }
        for (const auto& b : v->additiveRibbonBatches) { add(b.pipeline); add(b.giPipeline); }
        for (const auto& b : v->softBlendRibbonBatches) { add(b.pipeline); add(b.giPipeline); }
        for (const auto& b : v->softAdditiveRibbonBatches) { add(b.pipeline); add(b.giPipeline); }
        for (const auto& b : v->blendMeshBatches) { add(b.pipeline); add(b.giPipeline); }
        for (const auto& b : v->additiveMeshBatches) { add(b.pipeline); add(b.giPipeline); }
        for (const auto& b : v->gpuBatches) { add(b.pipeline); add(b.giPipeline); }
      }
    }
    if (rhi::Buffer* skinPalette = animationHost_.jointPaletteBuffer();
        skinPalette != nullptr &&
        std::ranges::any_of(variant.items, [](const DrawItem& item) { return item.skinBuffer != nullptr; })) {
      const auto variantIdx = static_cast<std::size_t>(&variant - variants.data());
      const auto fullVariantItems =
          variant.beforePlanarCulling.empty() ? std::span(variant.items) : std::span(variant.beforePlanarCulling);
      const auto variantLocalCasters =
          variant.originalShadowCasters.empty() ? fullVariantItems : variant.originalShadowCasters;
      const auto variantCasters = (variant.omitDirectionalShadowCasters || variant.lighting.directionalLightCount == 0)
                                      ? std::span<const DrawItem>{}
                                      : variantLocalCasters;
      renderer::PreparedLiveView skinPrepared{};
#ifdef ATLANTIS_DEFERRED_FRAME
      skinPrepared.deferredActive = scratch->deferred.resolve != nullptr;
#endif
      if (const auto variantLocalLight = toRendererLocalShadowLight(variant.lighting)) {
        if (const auto builtLocalShadow =
                renderPipeline_->localShadowInput(*variantLocalLight, scratch->localShadow.get(), variantLocalCasters)) {
          skinPrepared.localShadow.emplace(*builtLocalShadow);
        }
      }
      if (ao && ao->input) skinPrepared.ambientOcclusion.emplace(*ao->input);
      if (gi && gi->input) skinPrepared.diffuseGi.emplace(*gi->input);

      std::optional<renderer::DirectionalShadowCascadeInput> skinCascades;
      if (scratch->cascadeShadow && variant.lighting.directionalLightCount != 0 && variant.shadowCascadeDistance > 0.0f &&
          renderPipeline_->localShadowCaster() != nullptr) {
        skinCascades.emplace(renderer::DirectionalShadowCascadeInput{
            .atlas = *scratch->cascadeShadow,
            .opaquePipeline = *renderPipeline_->localShadowCaster(),
            .tileSize = scratch->cascadeTileSize,
            .maskPipelinesByDrawItem =
                variantCasters.empty() ? std::span<rhi::Pipeline* const>{}
                                       : std::span<rhi::Pipeline* const>(variant.maskShadowPipelines),
        });
      }
      std::optional<renderer::PlanarReflectionInput> skinPlanar;
      if (planarView) skinPlanar.emplace(renderer::SceneRenderPipeline::buildPlanarReflectionInput(scratch->planar));
      const renderer::LiveViewRecordBindings skinBindings{
          .cameraUniformBuffer = *cameraBuffer_,
          .outputTransformPipeline = *output,
          .drawItems = variant.items,
          .shadowCasterDrawItems = variantCasters,
          .planar = skinPlanar ? &*skinPlanar : nullptr,
          .directionalCascades = skinCascades ? &*skinCascades : nullptr,
          .skinJointPaletteBuffer = skinPalette,
      };
      if (auto builtSkin = renderPipeline_->prepareSkinning(scratch->skinView, skinPrepared, skinBindings)) {
        auto& dst = preparedSkinning[variantIdx];
        dst.mainPipelines.assign(builtSkin->mainPipelinesByDrawItem.begin(), builtSkin->mainPipelinesByDrawItem.end());
        dst.maskPipelines.assign(builtSkin->cascadeMaskPipelinesByDrawItem.begin(),
                                 builtSkin->cascadeMaskPipelinesByDrawItem.end());
        builtSkin->mainPipelinesByDrawItem = dst.mainPipelines;
        builtSkin->cascadeMaskPipelinesByDrawItem = dst.maskPipelines;
        for (rhi::Pipeline* p : dst.mainPipelines) add(p);
        add(builtSkin->shadowCastPipeline);
        add(builtSkin->cascadeOpaquePipeline);
        for (rhi::Pipeline* p : dst.maskPipelines) add(p);
        dst.input.emplace(*builtSkin);
      }
    }
    if (variant.wind.has_value() && variant.wind->active() && scratch->cascadeShadow &&
        variant.lighting.directionalLightCount != 0 && variant.shadowCascadeDistance > 0.0f &&
        renderPipeline_->localShadowCaster() != nullptr) {
      const auto variantIdx = static_cast<std::size_t>(&variant - variants.data());
      const auto fullVariantItems =
          variant.beforePlanarCulling.empty() ? std::span(variant.items) : std::span(variant.beforePlanarCulling);
      const auto variantLocalCasters =
          variant.originalShadowCasters.empty() ? fullVariantItems : variant.originalShadowCasters;
      const auto variantCasters = (variant.omitDirectionalShadowCasters || variant.lighting.directionalLightCount == 0)
                                      ? std::span<const DrawItem>{}
                                      : variantLocalCasters;
      renderer::PreparedLiveView instPrepared{};
#ifdef ATLANTIS_DEFERRED_FRAME
      instPrepared.deferredActive = scratch->deferred.resolve != nullptr;
#endif
      if (const auto variantLocalLight = toRendererLocalShadowLight(variant.lighting)) {
        if (const auto builtLocalShadow =
                renderPipeline_->localShadowInput(*variantLocalLight, scratch->localShadow.get(), variantLocalCasters)) {
          instPrepared.localShadow.emplace(*builtLocalShadow);
        }
      }
      if (ao && ao->input) instPrepared.ambientOcclusion.emplace(*ao->input);
      if (gi && gi->input) instPrepared.diffuseGi.emplace(*gi->input);
      const renderer::DirectionalShadowCascadeInput instCascades{
          .atlas = *scratch->cascadeShadow,
          .opaquePipeline = *renderPipeline_->localShadowCaster(),
          .tileSize = scratch->cascadeTileSize,
          .maskPipelinesByDrawItem =
              variantCasters.empty() ? std::span<rhi::Pipeline* const>{}
                                     : std::span<rhi::Pipeline* const>(variant.maskShadowPipelines),
      };
      std::optional<renderer::PlanarReflectionInput> instPlanar;
      if (planarView) instPlanar.emplace(renderer::SceneRenderPipeline::buildPlanarReflectionInput(scratch->planar));
      const renderer::LiveViewRecordBindings instBindings{
          .cameraUniformBuffer = *cameraBuffer_,
          .outputTransformPipeline = *output,
          .drawItems = variant.items,
          .shadowCasterDrawItems = variantCasters,
          .planar = instPlanar ? &*instPlanar : nullptr,
          .directionalCascades = &instCascades,
          .wind = variant.wind,
      };
      if (auto builtInst = renderPipeline_->prepareInstancing(scratch->skinView, instPrepared, instBindings)) {
        auto& dst = preparedInstancing[variantIdx];
        dst.mainPipelines.assign(builtInst->mainPipelinesByDrawItem.begin(), builtInst->mainPipelinesByDrawItem.end());
        dst.maskPipelines.assign(builtInst->cascadeMaskPipelinesByDrawItem.begin(),
                                 builtInst->cascadeMaskPipelinesByDrawItem.end());
        builtInst->mainPipelinesByDrawItem = dst.mainPipelines;
        builtInst->cascadeMaskPipelinesByDrawItem = dst.maskPipelines;
        for (rhi::Pipeline* p : dst.mainPipelines) add(p);
        add(builtInst->shadowCastPipeline);
        add(builtInst->cascadeOpaquePipeline);
        for (rhi::Pipeline* p : dst.maskPipelines) add(p);
        dst.input.emplace(*builtInst);
      }
    }
    const auto checked = device_->checkIsolatedBindings(variant.pipelines);
#ifdef ATLANTIS_DEFERRED_FRAME
    if (checked.isErr() && sceneScreenshot && (planarView || scratch->deferred.resolve)) {
      variant.pipelines.clear();
      restoreCaptureItems(variant);
      const bool retryWithoutPlanar = planarView.has_value();
      const bool retryWithoutGi = !retryWithoutPlanar && scratch->deferred.gi.trace[0] != nullptr;
      scratch.reset();
      return captureNormalFrames(extent, camera, variants, pngs, config, {}, true, screenshotOverlay,
          retryWithoutPlanar ? captureForwardReason : retryWithoutGi ? std::string_view{} : "variant-capture-bindings",
          peakObservedBytes, skipDeferredGi || retryWithoutGi, skipPlanar || retryWithoutPlanar);
    }
#endif
    if (checked.isErr())
      return checked.error() == rhi::CommandListCreateError::IsolatedBindingBudgetExceeded
                        ? E::BudgetExceeded : E::CaptureFailed;
  }
  if (!screenshotAlreadyWaitedIdle && device_->waitIdle().isErr()) {
    lifecycle_.markFailed();
    return E::CaptureFailed;
  }
  const bool hasDofDepth = captureTemporalDepth &&
      std::ranges::any_of(preparedDof, [](const auto& input) { return input.has_value(); });
  auto readback = device_->createBuffer({.purpose = rhi::BufferPurpose::Readback, .sizeBytes = bytes});
  auto target = device_->createOffscreenTarget({.extent = extent, .format = *lastSeenFormat_});
  if (readback.isErr() || target.isErr()) return E::CaptureFailed;
  scratch->readback = std::move(readback.value());
  scratch->output = std::move(target.value());
#ifdef ATLANTIS_DEFERRED_FRAME
  if (sceneScreenshot) {
    if (scratch->deferred.depth) {
      scratch->depth = std::move(scratch->deferred.depth);
    } else if (!hasDofDepth && !scratch->depth) {
      auto depth = device_->createTexture({.extent = extent,
                                          .sampled = screenshotDecals.has_value() || screenshotWater.has_value() ||
                                                     vfxHost_.needsSampleableDepth(),
                                          .debugName = ATL_DEBUG_NAME("deferred_capture_forward_depth"),
                                          .allocation = limit});
      if (depth.isErr()) return scratchFailure(depth.error() == rhi::TextureCreateError::BudgetExceeded ? "budget" : "capture-depth");
      charge();
      scratch->depth = std::move(depth.value());
    }
  } else
#endif
  {
    auto uniform = device_->createBuffer({.purpose = rhi::BufferPurpose::Uniform, .sizeBytes = kCameraUniformBufferSizeBytes});
    auto shadowUniform = device_->createBuffer({.purpose = rhi::BufferPurpose::Uniform, .sizeBytes = sizeof(CameraMatrices)});
    auto shadow = device_->createShadowMap({.extent = {1024, 1024}});
    if (!hasDofDepth) {
      auto depth = device_->createTexture({.extent = extent, .format = rhi::DepthFormat::D32Sfloat});
      if (depth.isErr()) return E::CaptureFailed;
      scratch->depth = std::move(depth.value());
    }
    auto hdr = device_->createHdrColorTarget({.extent = extent});
    if (uniform.isErr() || shadowUniform.isErr() || shadow.isErr() || hdr.isErr()) return E::CaptureFailed;
    scratch->camera = std::move(uniform.value());
    scratch->shadowSpace = std::move(shadowUniform.value());
    scratch->shadow = std::move(shadow.value());
    scratch->hdr = std::move(hdr.value());
    if (wantsBloom) {
      auto bloom = renderer::createBloomTargets(*device_, extent);
      if (bloom.isErr()) return E::CaptureFailed;
      scratch->bloom.emplace(std::move(bloom.value()));
    }
  }
  auto borrow = scratch->output->acquireTarget();
  if (borrow.isErr()) return E::CaptureFailed;
  scratch->target = std::move(borrow.value());

  std::optional<renderer::EnvironmentLighting> environment;
  if (environmentLightingResources_) environment.emplace(environmentLightingResources_->borrowedView());
  for (std::size_t i = 0; i < variants.size(); ++i) {
    const auto& variant = variants[i];
    const auto& active = variant.camera;
    FrameLightingData variantLighting = variant.lighting;
    std::optional<DirectionalShadowCascadeData> cascadeData;
    const SurfaceRealismSettings& lookRealism = lightHost_.surfaceRealism();
    if (scratch->cascadeShadow && scratch->cascadeTileSize > 0 && variantLighting.directionalLightCount != 0 &&
        variant.shadowCascadeDistance > 0.0f) {
      const auto& dir = variantLighting.directionalLights[0].direction;
      cascadeData = computeDirectionalShadowCascades(camera, Vec3{dir[0], dir[1], dir[2]},
                                                     variant.shadowCascadeDistance, scratch->cascadeTileSize);
      if (lookRealism.shadowSoftnessTan > 0.0f) {
        cascadeData->params[2] = lookRealism.shadowSoftnessTan;
        cascadeData->params[3] = lookRealism.shadowMaxPenumbraTexels;
      }
      variantLighting.directionalShadowCascadeCount = kDirectionalShadowCascadeCount;
    } else {
      variantLighting.directionalShadowCascadeCount = 0;
    }
    SkyAtmosphereData lookSkyData = toGpuSkyAtmosphereData(lightHost_.skyAtmosphere());
    lookSkyData.cloudParams1[3] = lookRealism.foliageTranslucency;
    const std::array<float, 36>* lookIrradiance =
        (lightHost_.skyAtmosphere().enabled && lightHost_.skyAtmosphere().driveAmbientSh)
            ? &lightHost_.resolveProceduralSkyIrradianceSh(variantLighting)
            : (environmentLightingResources_ ? &environmentLightingResources_->irradianceSh : nullptr);
    const auto shadowClip = writeLookUniforms(
        *scratch, camera, variantLighting, active, lookIrradiance,
        variant.shadowDepthOffset, variant.shadowWidth, cascadeData ? &*cascadeData : nullptr,
        variant.fogOverride ? &*variant.fogOverride : nullptr, &variant.spotData, &variant.windData, &lookSkyData);
    std::optional<renderer::PlanarReflectionInput> planar;
    if (planarView) planar.emplace(writePlanarReflection(scratch->planar, *planarView, *scratch->camera));
    auto commands = device_->createIsolatedCommandList(variant.pipelines);
#ifdef ATLANTIS_DEFERRED_FRAME
    if (commands.isErr() && sceneScreenshot && (planarView || scratch->deferred.resolve)) {
      variants[i].pipelines.clear();
      restoreCaptureItems(variants[i]);
      const bool retryWithoutPlanar = planarView.has_value();
      const bool retryWithoutGi = !retryWithoutPlanar && scratch->deferred.gi.trace[0] != nullptr;
      scratch.reset();
      return captureNormalFrames(extent, camera, variants, pngs, config, {}, true, screenshotOverlay,
          retryWithoutPlanar ? captureForwardReason : retryWithoutGi ? std::string_view{} : "allocation-capture-bindings",
          std::max(peakObservedBytes, peakBudget - remaining),
          skipDeferredGi || retryWithoutGi, skipPlanar || retryWithoutPlanar);
    }
    if (sceneScreenshot && commands.isOk()) {
      renderer::SceneRenderPipeline::reportRenderPath(
          "capture", extent, RenderPath::Deferred, scratch->deferred.resolve != nullptr,
          captureReason.empty() ? "admitted" : captureReason, peakBudget - remaining);
      if (!planarReceiver_) {
        scratch->planar.disposition = "unmarked";
        renderer::SceneRenderPipeline::reportPlanarPath(
            "capture", scratch->deferred.resolve != nullptr, false, scratch->planar, peakBudget - remaining);
      }
      const auto* const ao = !preparedAo.empty() && preparedAo[i].input ? &*preparedAo[i].input : nullptr;
      ATLANTIS_LOG_INFO("AO path view=capture route={} requested={} depth={} ao_bytes={}",
          scratch->deferred.resolve ? "deferred" : "forward", variant.camera.camera.ambientOcclusion ? "on" : "off",
          renderer::SceneRenderPipeline::describeAo(variant.camera.camera.ambientOcclusion, ao),
          scratch->deferred.resolve ? scratch->deferred.ao.allocationBytes : ao ? scratch->ao.allocationBytes : 0);
      if (active.camera.temporalAntialiasing) {
        ATLANTIS_LOG_INFO("TAA path view=capture route={} requested=on effective={} history_bytes={}",
            scratch->deferred.resolve ? "deferred" : "forward",
            !temporalResolveNeeded(active.camera) || captureTemporal.history[0] ? "cold" : "off",
            captureTemporal.historyBytes);
      }
      if (active.camera.depthOfField.active()) {
        const bool activeDof = !preparedDof.empty() && preparedDof[i].has_value();
        ATLANTIS_LOG_INFO("DoF path view=capture route={} requested=on effective={} reason={} dof_bytes={} dof_depth_bytes={}",
            scratch->deferred.resolve ? "deferred" : "forward", activeDof ? "active" : "off",
            activeDof ? std::string_view{"active"} : coldForwardDofRefusal.empty() ? scratch->dof.refusal : coldForwardDofRefusal,
            scratch->dof.colorBytes + scratch->dof.continuationBytes, scratch->dof.depthBytes);
      }
      if (active.camera.screenSpaceDiffuseGi) {
        const auto& forward = preparedGi[i];
        const auto& gi = scratch->deferred.gi;
        const bool activeGi = static_cast<bool>(gi.trace[0]) || forward.input.has_value();
        ATLANTIS_LOG_INFO("SSGI path view=capture route={} requested=on effective={} reason={} gi_bytes={}",
            scratch->deferred.resolve ? "deferred" : "forward", activeGi ? "active" : "off",
            activeGi ? std::string_view{"active"} : scratch->deferred.resolve ? gi.refusal : forward.resources.refusal,
            gi.bytes + forward.resources.imageBytes + forward.resources.depthBytes);
      }
      ATLANTIS_LOG_INFO("Deferred capture allocations peak_bytes={} live_bytes={} composed_bytes={}",
                        std::max(peakObservedBytes, peakBudget - remaining), liveBytes, peakBudget - remaining);
    }
#endif
    if (commands.isErr()) return E::CaptureFailed;
    std::optional<renderer::BloomInput> bloom;
    if (active.camera.bloom.strength > 0.0f) {
      bloom.emplace(renderer::BloomInput{.targets = *scratch->bloom,
          .strength = active.camera.bloom.strength, .threshold = active.camera.bloom.threshold});
      for (std::size_t p = 0; p < bloomPipelines.size(); ++p) bloom->pipelines[p] = bloomPipelines[p].get();
    }
    const auto position = extractCameraWorldPosition(active.worldMatrix);
    const auto activeCam = toRendererCameraState(camera, active.worldMatrix, position);
    const auto activeEffects = toRendererEffects(active.camera, nullptr, blackSkyBackground_);
    const auto fullItems = variant.beforePlanarCulling.empty()
        ? std::span(variant.items) : std::span(variant.beforePlanarCulling);
    const auto localCasters = variant.originalShadowCasters.empty() ? fullItems : variant.originalShadowCasters;
    const auto casters = variant.omitDirectionalShadowCasters || variant.lighting.directionalLightCount == 0
        ? std::span<const DrawItem>{} : localCasters;
    const auto localLight = toRendererLocalShadowLight(variant.lighting);
    const auto localShadow =
        localLight ? renderPipeline_->localShadowInput(*localLight, scratch->localShadow.get(), localCasters)
                   : std::nullopt;
    const bool activeLensOn = active.camera.lens.active();
    const std::optional<renderer::LensOutput> activeLens =
        activeLensOn ? std::optional(renderer::LensOutput{
                           .vignetteIntensity = active.camera.lens.vignetteIntensity,
                           .vignetteSmoothness = active.camera.lens.vignetteSmoothness,
                           .vignetteRoundness = active.camera.lens.vignetteRoundness,
                           .vignetteRounded = active.camera.lens.vignetteRounded == world::VignetteRoundedSwitch::On,
                           .chromaticAberrationIntensity = active.camera.lens.chromaticAberrationIntensity,
                       })
                     : std::nullopt;
    std::optional<renderer::ShadowGradeOutput> shadowGrade;
    if (active.camera.shadowGrade.active()) {
      shadowGrade = renderPipeline_->prepareShadowGradeOutput(*lastSeenFormat_, activeEffects.shadowGrade, activeLensOn);
      if (!shadowGrade) return E::CaptureFailed;
    }
    std::optional<renderer::TemporalAntialiasingInput> temporal;
    if (temporalResolveNeeded(active.camera) && renderPipeline_->prepareTemporalResources(
        captureTemporal, captureTemporalDepth, extent,
        vfxHost_.hasVisibleParticles() || std::ranges::any_of(variant.items, [](const auto& item) {
          return renderer::isTransparentAlphaMode(item.material->alphaMode());
        }))) {
      temporal.emplace(renderPipeline_->temporalInput(
          captureTemporal, activeCam, std::exp2(activeEffects.exposureCompensationEv)));
    }
    const auto lookLut = prepareLookLutOutput(*lastSeenFormat_, active.camera);
    const ColorGradingSettings& cgExec = lightHost_.colorGrading();
    const renderer::ViewColorGradingSettings viewCgExec{
        .toneMapOperator = static_cast<renderer::ToneMapOperator>(cgExec.toneMapOperator),
        .exposureBiasEv = cgExec.exposureBiasEv,
        .contrast = cgExec.contrast,
        .saturation = cgExec.saturation,
        .temperature = cgExec.temperature,
        .tint = cgExec.tint,
        .agxPunchy = cgExec.agxPunchy,
        .liftRgb = cgExec.liftRgb,
        .gammaRgb = cgExec.gammaRgb,
        .gainRgb = cgExec.gainRgb,
    };
    const auto filmicOutput =
        viewCgExec.active()
            ? renderPipeline_->prepareFilmicOutput(*lastSeenFormat_, viewCgExec, shadowGrade.has_value(),
                                                   lookLut.has_value(), activeLens.has_value())
            : std::nullopt;
    const auto* gi = !preparedGi.empty() && preparedGi[i].input ? &*preparedGi[i].input : nullptr;
    const auto* dof = !preparedDof.empty() && preparedDof[i] ? &*preparedDof[i] : nullptr;
#ifdef ATLANTIS_DEFERRED_FRAME
    std::optional<renderer::DeferredFrameInput> deferred;
    std::optional<renderer::DeferredDiffuseGiInput> deferredGi;
    renderer::DeferredDiffuseGiConstants deferredGiConstants{};
    if (scratch->deferred.resolve) {
      auto& resources = scratch->deferred;
      if (resources.gi.trace[0]) {
        deferredGiConstants = renderer::SceneRenderPipeline::deferredDiffuseGiConstants(
            activeCam, extent, {}, std::exp2(activeEffects.exposureCompensationEv), 0U, false, false);
        deferredGi.emplace(renderer::DeferredDiffuseGiInput{
            .trace = *resources.gi.trace[0],
            .previousTrace = nullptr,
            .previousColor = nullptr,
            .composition = *resources.gi.composition,
            .tracePipeline = *resources.gi.tracePipeline,
            .compositionPipeline = *resources.gi.compositionPipeline,
            .linearSampler = resources.gi.linearSampler.get(),
            .traceIncoming = rhi::ResourceState::Undefined,
            .constants = deferredGiConstants,
        });
      }
      const renderer::DeferredFrameConstants constants{
          renderer::inverseRelativeProjection(camera.view, camera.projection),
          {1.0f / extent.width, 1.0f / extent.height},
          0u,
          0u,
          {lightHost_.contactShadows().strength, lightHost_.contactShadows().lengthMeters,
           lightHost_.contactShadows().thicknessMeters, lightHost_.contactShadows().distanceScale}};
      const auto receivers = resources.ao.halfImage ? std::span<const std::uint8_t>(deferredAoDraws.receivers)
                                                   : std::span<const std::uint8_t>{};
      deferred.emplace(renderer::DeferredFrameInput{
          {resources.records[0].get(), resources.records[1].get(), resources.records[2].get()},
          *resources.resolve, *resources.sampler, constants, resources.blend.get(), resources.copy.get(), true, receivers,
          deferredGi ? &*deferredGi : nullptr});
    }
#endif
    auto& captureDepth = (hasDofDepth || temporal || gi) ? *captureTemporalDepth : *scratch->depth;
    const auto captureClip = renderer::cameraViewProjection(camera.view, camera.projection);
    const auto primaryClip =
        temporal ? renderer::temporalFrustumClip(captureClip, static_cast<float>(extent.width),
                                                 static_cast<float>(extent.height))
                 : captureClip;
    std::optional<renderer::DirectionalShadowCascadeInput> directionalCascades;
    if (cascadeData && scratch->cascadeShadow && renderPipeline_->localShadowCaster()) {
      directionalCascades.emplace(renderer::DirectionalShadowCascadeInput{
          .atlas = *scratch->cascadeShadow,
          .opaquePipeline = *renderPipeline_->localShadowCaster(),
          .cascadeViewProjections = {cascadeData->viewProjection[0], cascadeData->viewProjection[1],
                                     cascadeData->viewProjection[2], cascadeData->viewProjection[3]},
          .tileSize = scratch->cascadeTileSize,
          .maskPipelinesByDrawItem =
              casters.empty() ? std::span<rhi::Pipeline* const>{}
                              : std::span<rhi::Pipeline* const>(variant.maskShadowPipelines),
      });
    }
    // captureLookVfx was prepared before checkIsolatedBindings() so its pipelines are included in the isolated pool.
#ifdef ATLANTIS_DEFERRED_FRAME
    const bool drawUi =
        sceneScreenshot && uiRenderHost_.hasBatches() && uiRenderHost_.prepareForFormat(*device_, *lastSeenFormat_);
    const bool drawHud =
        sceneScreenshot && hudHost_.hasCommands() && hudHost_.prepareForFormat(*device_, *lastSeenFormat_);
    const auto finalState =
        (screenshotOverlay || drawUi || drawHud) ? rhi::ResourceState::ColorAttachmentOutput : rhi::ResourceState::TransferSource;
    const auto sceneEnd =
#else
    const auto finalState = rhi::ResourceState::TransferSource;
#endif
    renderPipeline_->renderer().drawFrame(*commands.value(), renderer::FrameRenderParams{
        .colorTarget = *scratch->target,
        .depthTarget = captureDepth,
        .cameraUniformBuffer = *scratch->camera,
        .drawItems = variant.items,
        .finalColorState = finalState,
        .hdrColorTarget = *scratch->hdr,
        .fullscreenTriangleVertexBuffer = renderPipeline_->fullscreenTriangleVertexBuffer(),
        .fullscreenTriangleIndexBuffer = renderPipeline_->fullscreenTriangleIndexBuffer(),
        .outputTransformPipeline = *output,
        .outputTransformSampler = renderPipeline_->outputTransformSampler(),
        .outputTransformExposureCompensationEv = active.camera.exposureCompensationEv,
        .environmentLighting = environment ? &*environment : nullptr,
        .skyPipeline = renderPipeline_->skyPipeline(),
        .shadowMap = *scratch->shadow,
        .shadowMapSampler = renderPipeline_->shadowMapSampler(),
        .shadowCastPipeline = renderPipeline_->shadowCastPipeline(),
        .shadowLightSpaceBuffer = *scratch->shadowSpace,
        .shadowCasterDrawItems = casters,
        .cameraWorldPosition = std::array{position.x, position.y, position.z},
        .bloom = bloom ? &*bloom : nullptr,
        .localShadow = localShadow ? &*localShadow : nullptr,
        .planar = planar ? &*planar : nullptr,
        .shadowGrade = shadowGrade ? &*shadowGrade : nullptr,
        .ambientOcclusion = !preparedAo.empty() && preparedAo[i].input ? &*preparedAo[i].input : nullptr,
        .temporal = temporal ? &*temporal : nullptr,
        .diffuseGi = gi,
        .lookLut = lookLut ? &*lookLut : nullptr,
        .depthOfField = dof,
#ifdef ATLANTIS_DEFERRED_FRAME
        .deferred = deferred ? &*deferred : nullptr,
#endif
        .lens = activeLens ? &*activeLens : nullptr,
        .blackSkyBackground = blackSkyBackground_,
        .primaryFrustumClip = primaryClip,
        .shadowFrustumClip = casters.empty() ? std::nullopt : shadowClip,
        .directionalCascades = directionalCascades ? &*directionalCascades : nullptr,
        .instancing = (!preparedInstancing.empty() && preparedInstancing[i].input) ? &*preparedInstancing[i].input : nullptr,
        .skinning = (!preparedSkinning.empty() && preparedSkinning[i].input) ? &*preparedSkinning[i].input : nullptr,
#ifdef ATLANTIS_DEFERRED_FRAME
        .projectedDecals = screenshotDecals ? &*screenshotDecals : nullptr,
        .waterSurfaces = screenshotWater ? &*screenshotWater : nullptr,
#endif
        .lodCamera = lodHost_.hasGroups()
                         ? std::optional(lodHost_.makeCameraParams(
                               std::array<float, 3>{position.x, position.y, position.z}, camera.projection))
                         : std::nullopt,
        .vfxParticles = captureLookVfx ? &*captureLookVfx : nullptr,
        .wind = variant.wind,
        .filmicOutput = filmicOutput ? &*filmicOutput : nullptr,
    });
#ifdef ATLANTIS_DEFERRED_FRAME
    if (screenshotOverlay) {
      const renderer::ViewportOverlayResources resources{*viewportOverlayTestedPipeline_, *viewportOverlayOnTopPipeline_,
          *selectionMaskPipeline_, *selectionOutlinePipeline_, *scratch->overlayCamera, *scratch->overlayVertices,
          *scratch->overlayIndices, renderPipeline_->fullscreenTriangleVertexBuffer(),
          renderPipeline_->fullscreenTriangleIndexBuffer(), *scratch->overlayMaskTarget, *selectionMaskSampler_,
          renderer::SceneRenderPipeline::isSrgbFormat(scratch->target->format())};
      static_cast<void>(renderPipeline_->renderer().drawViewportOverlay(*commands.value(), *scratch->target, captureDepth,
          sceneEnd, (drawUi || drawHud) ? rhi::ResourceState::ColorAttachmentOutput : rhi::ResourceState::TransferSource,
          {camera.view, camera.projection}, *screenshotOverlay, resources));
    }
    if (drawUi || drawHud) {
      const auto submitted = device_->submit(std::move(commands.value()), *scratch->target);
      if (submitted.isErr()) {
        if (submitted.error() == rhi::SubmitError::DeviceLost) lifecycle_.markFailed();
        return E::CaptureFailed;
      }
      if (device_->waitIdle().isErr()) {
        incompleteRenderLook_ = std::move(scratch);
        lifecycle_.markFailed();
        return E::CaptureFailed;
      }
      auto overlayCmd = device_->createCommandList();
      if (overlayCmd.isErr()) return E::CaptureFailed;
      if (drawUi) {
        uiRenderHost_.drawInto(renderPipeline_->renderer(), *device_, *overlayCmd.value(), *scratch->target,
                               rhi::ResourceState::ColorAttachmentOutput,
                               drawHud ? rhi::ResourceState::ColorAttachmentOutput : rhi::ResourceState::TransferSource);
      }
      if (drawHud) {
        hudHost_.drawInto(renderPipeline_->renderer(), *device_, *overlayCmd.value(), *scratch->target,
                          rhi::ResourceState::ColorAttachmentOutput, rhi::ResourceState::TransferSource);
      }
      if (!recordLookReadback(*overlayCmd.value(), *scratch->target, *scratch->readback)) return E::CaptureFailed;
      const auto overlaySubmitted = device_->submit(std::move(overlayCmd.value()), *scratch->target);
      if (overlaySubmitted.isErr()) {
        if (overlaySubmitted.error() == rhi::SubmitError::DeviceLost) lifecycle_.markFailed();
        return E::CaptureFailed;
      }
      if (device_->waitIdle().isErr()) {
        incompleteRenderLook_ = std::move(scratch);
        lifecycle_.markFailed();
        return E::CaptureFailed;
      }
    } else
#endif
    {
      if (!recordLookReadback(*commands.value(), *scratch->target, *scratch->readback))
        return E::CaptureFailed;
      const auto submitted = device_->submit(std::move(commands.value()), *scratch->target);
      if (submitted.isErr()) {
        if (submitted.error() == rhi::SubmitError::DeviceLost) lifecycle_.markFailed();
        return E::CaptureFailed;
      }
      if (device_->waitIdle().isErr()) {
        incompleteRenderLook_ = std::move(scratch);
        lifecycle_.markFailed();
        return E::CaptureFailed;
      }
    }
    const auto* pixels = static_cast<const std::uint8_t*>(scratch->readback->mappedData());
    std::vector<std::uint8_t> rgba(pixels, pixels + bytes);
    const bool bgra = *lastSeenFormat_ == rhi::Format::Bgra8Srgb || *lastSeenFormat_ == rhi::Format::Bgra8Unorm;
    for (std::size_t p = 0; p < rgba.size(); p += 4) {
      if (bgra) std::swap(rgba[p], rgba[p + 2]);
      rgba[p + 3] = 255;
    }
    auto png = detail::encodeCapturePng(extent.width, extent.height, rgba, bytes * 2);
    if (!png) return E::CaptureFailed;
    pngs[i] = std::move(*png);
  }
  return {};
}

connection::RenderLookCaptureResult RuntimeApplication::captureRenderLook(
    const connection::RenderLookCaptureRequest& request,
    const std::array<asset_system::ValidatedSceneData, 2>& looks, const BootstrapConfig& config) {
  using E = connection::RenderLookCaptureError;
  using R = connection::RenderLookCaptureResult;
  if (const auto error = checkCaptureAdmission(request.extent, request.generation, request.paths)) return R::Err(*error);
  const rhi::Extent2D extent{request.extent.width, request.extent.height};
  const auto camera = extractCameraMatrices(request.camera.worldMatrix, request.camera.fovYRadians,
      request.camera.nearZ, request.camera.farZ, static_cast<float>(extent.width) / static_cast<float>(extent.height));
  if (camera.isErr()) return R::Err(E::InvalidRequest);
  std::array<detail::CaptureVariant, 2> variants{};
  for (std::size_t i = 0; i < variants.size(); ++i) {
    auto baked = world::bakeScene(looks[i]);
    const auto active = collectActiveCamera(baked);
    float shadowDepthOffset = 0.0f;
    float shadowWidth = 16.0f;
    float shadowCascadeDistance = 0.0f;
    const auto lighting = extractFrameLightingData(collectLights(baked, resolveLocalShadowLight(looks[i], baked)),
                                                   &shadowDepthOffset, &shadowWidth, &shadowCascadeDistance);
    if (!active || lighting.isErr()) return R::Err(E::InvalidRequest);
    const auto renderables = collectRenderables(baked);
    for (const auto& item : renderables) {
      if (!meshResourceMap_.contains(item.renderable.meshAsset) ||
          (item.renderable.materialAsset && !materialResourceMap_.contains(*item.renderable.materialAsset)))
        return R::Err(E::Unavailable);
    }
    auto& variant = variants[i];
    variant.camera = *active;
    variant.camera.worldMatrix = request.camera.worldMatrix;
    variant.lighting = lighting.value();
    variant.shadowDepthOffset = shadowDepthOffset;
    variant.shadowWidth = shadowWidth;
    variant.shadowCascadeDistance = shadowCascadeDistance;
    variant.items = assembleCaptureDrawItems(renderables);
  }


  std::array<std::vector<std::uint8_t>, 2> pngs;
  if (const auto error = captureNormalFrames(extent, camera.value(), variants, pngs, config)) return R::Err(*error);
  connection::RenderLookCapturedPair result{request.document, request.apply, request.generation,
      request.basis.activeCamera, {}, {}, request.looks};
  for (std::size_t i = 0; i < variants.size(); ++i) {
    const auto& variant = variants[i];
    result.frames[i] = detail::toFrameData(variant.lighting, camera.value(), variant.items.size(),
        variant.camera.camera.exposureCompensationEv);
    result.images[i] = {request.paths[i], extent.width, extent.height};
  }
  if (!saveLookPair(request.paths, pngs)) return R::Err(E::CaptureFailed);
  return R::Ok(std::move(result));
}

namespace {

std::optional<std::vector<std::uint32_t>> readDiagnosticSpirv(const std::filesystem::path& path) {
  std::ifstream file(path, std::ios::binary | std::ios::ate);
  const auto bytes = static_cast<std::streamoff>(file.tellg());
  if (bytes <= 0 || bytes > 1024 * 1024 || bytes % 4 != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4);
  file.seekg(0);
  if (!file.read(reinterpret_cast<char*>(words.data()), bytes)) return {};
  return words;
}

}  // namespace

std::optional<connection::RenderLookCaptureError> RuntimeApplication::captureMaterialData(
    rhi::Extent2D extent, const CameraMatrices& camera, const DrawItem& item,
    std::unique_ptr<rhi::Pipeline> pipeline, const rhi::SampledTexture* texture,
    const std::array<float, 4>& parameters, rhi::Format format, std::vector<std::uint8_t>& png,
    std::optional<std::array<std::uint32_t, 2>> coveredPixel) {
  using E = connection::RenderLookCaptureError;
  const auto bytes = static_cast<std::size_t>(extent.width) * extent.height * 4;
  auto scratch = std::make_shared<detail::RenderLookResources>();
  scratch->diagnosticPipeline = std::move(pipeline);
  const std::array uniforms{camera.view, camera.projection};
  auto buffer = device_->createBuffer({.purpose = rhi::BufferPurpose::Uniform,
      .sizeBytes = sizeof(uniforms) + sizeof(parameters)});
  auto depth = device_->createTexture({.extent = extent, .format = rhi::DepthFormat::D32Sfloat});
  auto readback = device_->createBuffer({.purpose = rhi::BufferPurpose::Readback, .sizeBytes = bytes});
  auto output = device_->createOffscreenTarget({.extent = extent, .format = format});
  if (buffer.isErr() || depth.isErr() || readback.isErr() || output.isErr()) return E::CaptureFailed;
  scratch->camera = std::move(buffer.value());
  scratch->depth = std::move(depth.value());
  scratch->readback = std::move(readback.value());
  scratch->output = std::move(output.value());
  auto target = scratch->output->acquireTarget();
  if (target.isErr()) return E::CaptureFailed;
  scratch->target = std::move(target.value());
  auto* data = static_cast<std::byte*>(scratch->camera->mappedData());
  std::memcpy(data, uniforms.data(), sizeof(uniforms));
  std::memcpy(data + sizeof(uniforms), parameters.data(), sizeof(parameters));
  const std::array pipelines{scratch->diagnosticPipeline.get()};
  auto commands = device_->createIsolatedCommandList(pipelines);
  if (commands.isErr()) return E::CaptureFailed;
  if (!renderPipeline_ ||
      !renderPipeline_->renderer().drawMaterialDiagnostic(*commands.value(), *scratch->target, *scratch->depth,
                                                          *scratch->camera, *scratch->diagnosticPipeline, item,
                                                          texture) ||
      !recordLookReadback(*commands.value(), *scratch->target, *scratch->readback))
    return E::CaptureFailed;
  const auto submitted = device_->submit(std::move(commands.value()), *scratch->target);
  if (submitted.isErr()) {
    if (submitted.error() == rhi::SubmitError::DeviceLost) lifecycle_.markFailed();
    return E::CaptureFailed;
  }
  if (device_->waitIdle().isErr()) {
    incompleteRenderLook_ = std::move(scratch);
    lifecycle_.markFailed();
    return E::CaptureFailed;
  }
  const auto* dataOut = static_cast<const std::uint8_t*>(scratch->readback->mappedData());
  if (coveredPixel) {
    const auto [x, y] = *coveredPixel;
    if (x >= extent.width || y >= extent.height) return E::InvalidRequest;
    const auto index = (static_cast<std::size_t>(y) * extent.width + x) * 4 + 3;
    if (dataOut[index] != 255) return E::TargetChanged;
  }
  auto encoded = detail::encodeCapturePng(extent.width, extent.height, {dataOut, bytes}, bytes * 2);
  if (!encoded) return E::CaptureFailed;
  png = std::move(*encoded);
  return {};
}

connection::DirectionalShadowDiagnosticResult RuntimeApplication::captureDirectionalShadowDiagnostic(
    const connection::DirectionalShadowDiagnosticRequest& request, asset_system::EntityGuid activeCamera,
    const BootstrapConfig& config) {
  using E = connection::RenderLookCaptureError;
  using R = connection::DirectionalShadowDiagnosticResult;
  if (const auto error = checkCaptureAdmission(request.extent, request.generation, request.paths)) return R::Err(*error);
  if (!scene_) return R::Err(E::Unavailable);
  if (request.viewport && (!viewportVisibilityEnabled_ || *request.viewport != visibilityStamp() ||
                           presentedVisibility_ != *request.viewport || visibility_)) return R::Err(E::StaleProjection);
  auto active = collectActiveCamera(*scene_);
  if (!active || scene_->entities.find(activeCamera) != scene_->activeCamera) return R::Err(E::StaleProjection);
  float shadowDepthOffset = 0.0f;
  float shadowWidth = 16.0f;
  float shadowCascadeDistance = 0.0f;
  const auto lighting = extractFrameLightingData(collectLights(*scene_, localShadowLight_), &shadowDepthOffset,
                                                 &shadowWidth, &shadowCascadeDistance);
  if (lighting.isErr() || lighting.value().directionalLightCount != 1) return R::Err(E::Unavailable);
  const auto& sun = lighting.value().directionalLights[0];
  if (sun.intensity <= 0 || std::ranges::none_of(sun.color, [](float channel) { return channel > 0; }))
    return R::Err(E::Unavailable);
  const rhi::Extent2D extent{request.extent.width, request.extent.height};
  const auto camera = extractCameraMatrices(request.camera.worldMatrix, request.camera.fovYRadians,
      request.camera.nearZ, request.camera.farZ, static_cast<float>(extent.width) / static_cast<float>(extent.height));
  if (camera.isErr()) return R::Err(E::InvalidRequest);
  const auto renderables = collectRenderables(*scene_);
  for (const auto& item : renderables) {
    if (!meshResourceMap_.contains(item.renderable.meshAsset) ||
        (item.renderable.materialAsset && !materialResourceMap_.contains(*item.renderable.materialAsset)))
      return R::Err(E::Unavailable);
  }
  active->worldMatrix = request.camera.worldMatrix;
  detail::CaptureVariant normal{*active, lighting.value(), assembleCaptureDrawItems(renderables), {}};
  normal.shadowDepthOffset = shadowDepthOffset;
  normal.shadowWidth = shadowWidth;
  normal.shadowCascadeDistance = shadowCascadeDistance;
  std::array variants{normal, normal};
  variants[1].omitDirectionalShadowCasters = true;
  std::array<std::vector<std::uint8_t>, 2> pngs;
  if (const auto error = captureNormalFrames(extent, camera.value(), variants, pngs, config)) return R::Err(*error);
  if (!saveLookPair(request.paths, pngs)) return R::Err(E::CaptureFailed);
  return R::Ok({request.document, request.apply, request.generation, activeCamera,
      detail::toFrameData(lighting.value(), camera.value(), normal.items.size(), active->camera.exposureCompensationEv),
      {connection::CapturedImage{request.paths[0], extent.width, extent.height},
       connection::CapturedImage{request.paths[1], extent.width, extent.height}}});
}

namespace detail {
struct MaterialDiagnosticBasis {
  DrawItem target;
  const asset_system::MaterialAssetData* recipe;
  CameraMatrices camera;
  CaptureVariant normal;
  std::optional<std::size_t> drawOrdinal;
};
}  // namespace detail

Result<detail::MaterialDiagnosticBasis, connection::RenderLookCaptureError> RuntimeApplication::resolveMaterialDiagnostic(
    const connection::MaterialDiagnosticTarget& requestedTarget, const std::optional<connection::ViewportStamp>& viewport,
    const connection::ViewportCamera& observation, rhi::Extent2D extent, const asset_system::AssetCatalog& catalog,
    asset_system::MaterialAlphaMode mode, bool locateDrawOrdinal) const {
  using E = connection::RenderLookCaptureError;
  using R = Result<detail::MaterialDiagnosticBasis, E>;
  if (!scene_) return R::Err(E::Unavailable);
  if (viewport && (!viewportVisibilityEnabled_ || *viewport != visibilityStamp() ||
                           presentedVisibility_ != *viewport || visibility_)) return R::Err(E::StaleProjection);
  const auto id = scene_->entities.find(requestedTarget.entity);
  if (!id) return R::Err(E::TargetChanged);
  const auto renderable = collectVisibleRenderables(*scene_, [&](auto entity) { return entity == *id; });
  if (renderable.size() != 1 || !renderable.front().renderable.materialAsset) return R::Err(E::TargetChanged);
  const auto& binding = renderable.front().renderable;
  const auto* mesh = catalog.find(binding.meshAsset);
  const auto* material = catalog.find(*binding.materialAsset);
  if (!mesh || mesh->type != asset_system::CatalogAssetType::Mesh || mesh->guid != requestedTarget.mesh ||
      !material || material->type != asset_system::CatalogAssetType::Material || material->guid != requestedTarget.material)
    return R::Err(E::TargetChanged);
  const auto recipe = materialDataMap_.find(*binding.materialAsset);
  if (recipe == materialDataMap_.end() || recipe->second.kind != asset_system::MaterialKind::PbrDirectLit ||
      recipe->second.alphaMode != mode) return R::Err(E::Unavailable);
  const auto target = assembleCaptureDrawItems(renderable);
  if (target.size() != 1 ||
      !target.front().material->sampledTexture() || !target.front().material->sampler()) return R::Err(E::Unavailable);
  const auto active = collectActiveCamera(*scene_);
  float shadowDepthOffset = 0.0f;
  float shadowWidth = 16.0f;
  float shadowCascadeDistance = 0.0f;
  const auto lighting = extractFrameLightingData(collectLights(*scene_, localShadowLight_), &shadowDepthOffset,
                                                 &shadowWidth, &shadowCascadeDistance);
  if (!active || lighting.isErr()) return R::Err(E::Unavailable);
  const auto camera = extractCameraMatrices(observation.worldMatrix, observation.fovYRadians,
      observation.nearZ, observation.farZ, static_cast<float>(extent.width) / static_cast<float>(extent.height));
  if (camera.isErr()) return R::Err(E::InvalidRequest);
  auto view = *active;
  view.worldMatrix = observation.worldMatrix;
  std::vector<RenderableExtractionInput> sceneRenderables;
  std::optional<std::size_t> drawOrdinal;
  if (locateDrawOrdinal) {
    const auto occurrences = collectCaptureRenderableOccurrences(*scene_);
    sceneRenderables.reserve(occurrences.size());
    for (const auto& [entity, input] : occurrences) {
      if (entity == *id) {
        if (drawOrdinal) return R::Err(E::TargetChanged);
        drawOrdinal = sceneRenderables.size();
      }
      sceneRenderables.push_back(input);
    }
    if (!drawOrdinal) return R::Err(E::TargetChanged);
  } else {
    sceneRenderables = collectRenderables(*scene_);
  }
  for (const auto& object : sceneRenderables) {
    if (!meshResourceMap_.contains(object.renderable.meshAsset) ||
        (object.renderable.materialAsset && !materialResourceMap_.contains(*object.renderable.materialAsset)))
      return R::Err(E::Unavailable);
  }
  auto draws = assembleCaptureDrawItems(sceneRenderables, locateDrawOrdinal ? &drawOrdinal : nullptr);
  if (locateDrawOrdinal && !drawOrdinal) return R::Err(E::TargetChanged);
  detail::CaptureVariant variant{view, lighting.value(), std::move(draws), {}};
  variant.shadowDepthOffset = shadowDepthOffset;
  variant.shadowWidth = shadowWidth;
  variant.shadowCascadeDistance = shadowCascadeDistance;
  return R::Ok({target.front(), &recipe->second, camera.value(), std::move(variant), drawOrdinal});
}

connection::GlassBindingPickResult RuntimeApplication::pickGlassMaterialBinding(
    const connection::GlassObservation& observation, const asset_system::AssetCatalog& catalog) const {
  using R = connection::GlassBindingPickResult;
  using E = connection::MaterialBindingPickError;
  if (!observation.valid()) return R::Err(E::InvalidRequest);
  const auto& pose = observation.camera;
  const auto& extent = observation.extent;
  const auto matrices = extractCameraMatrices(pose.worldMatrix, pose.fovYRadians, pose.nearZ, pose.farZ,
      static_cast<float>(extent.width) / static_cast<float>(extent.height));
  if (matrices.isErr()) return R::Err(E::InvalidRequest);
  const auto& [view, projection] = matrices.value();
  const float x = (2.0f * (static_cast<float>(observation.pixel[0]) + 0.5f) /
      static_cast<float>(extent.width) - 1.0f) / projection[0];
  const float y = (2.0f * (static_cast<float>(observation.pixel[1]) + 0.5f) /
      static_cast<float>(extent.height) - 1.0f) / projection[5];
  // Transform the view-space direction (x, y, -1) by the inverse view
  // rotation. Its length converts eye-space clip depth to ray distance.
  std::array<float, 3> direction{};
  for (std::size_t i = 0; i < direction.size(); ++i)
    direction[i] = x * view[4 * i] + y * view[4 * i + 1] - view[4 * i + 2];
  const float scale = std::hypot(direction[0], direction[1], direction[2]);
  if (!std::isfinite(scale) || scale <= 0.0f) return R::Err(E::InvalidRequest);
  for (auto& component : direction) component /= scale;
  const connection::MaterialBindingPickRequest request{
      {{pose.worldMatrix[12], pose.worldMatrix[13], pose.worldMatrix[14]}, direction},
      pose.nearZ * scale, pose.farZ * scale, observation.generation, observation.viewport};
  const auto hit = pickMaterialBindingWithAlphaMode(request, &catalog, asset_system::MaterialAlphaMode::Blend);
  if (hit.isErr()) return R::Err(hit.error());
  return R::Ok({observation, {hit.value().entity, hit.value().mesh, hit.value().material}, hit.value().distance});
}

connection::GlassDiagnosticResult RuntimeApplication::captureGlassDiagnostic(
    const connection::GlassDiagnosticRequest& request, const asset_system::AssetCatalog& catalog,
    const BootstrapConfig& config, const std::filesystem::path& shaderDirectory) {
  using E = connection::RenderLookCaptureError;
  using R = connection::GlassDiagnosticResult;
  const auto& observation = request.observation;
  if (!observation.valid()) return R::Err(E::InvalidRequest);
  if (const auto error = checkCaptureAdmission(observation.extent, observation.generation, request.paths))
    return R::Err(*error);
  const auto pick = pickGlassMaterialBinding(observation, catalog);
  if (pick.isErr() || pick.value().target != request.target) return R::Err(E::TargetChanged);
  const rhi::Extent2D extent{observation.extent.width, observation.extent.height};
  auto resolved = resolveMaterialDiagnostic(request.target, observation.viewport, observation.camera, extent,
                                             catalog, asset_system::MaterialAlphaMode::Blend);
  if (resolved.isErr()) return R::Err(resolved.error());
  auto& basis = resolved.value();
  const auto* texture = catalog.find(basis.recipe->textureAsset);
  if (!texture || texture->type != asset_system::CatalogAssetType::Texture) return R::Err(E::Unavailable);
  const auto vertex = readDiagnosticSpirv(shaderDirectory / "glass_opacity_diagnostic.vert.spv");
  const auto fragment = readDiagnosticSpirv(shaderDirectory / "glass_opacity_diagnostic.frag.spv");
  if (!vertex || !fragment) return R::Err(E::Unavailable);
  constexpr auto format = rhi::Format::Rgba8Unorm;
  auto pipeline = device_->createPipeline({
      .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
      .vertexInputLayout = {asset_system::kMeshArtifactVertexStrideBytes,
          {{0, asset_system::kMeshArtifactPositionOffsetBytes, rhi::VertexAttributeFormat::Float3},
           {1, asset_system::kMeshArtifactUv0OffsetBytes, rhi::VertexAttributeFormat::Float2}}},
      .colorFormat = format, .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = sizeof(Mat4), .sampledTextureBindingCount = 1, .isolatedBindingsOnly = true});
  if (pipeline.isErr()) return R::Err(E::CaptureFailed);
  const std::array bindings{pipeline.value().get()};
  const auto check = device_->checkIsolatedBindings(bindings);
  if (check.isErr())
    return R::Err(check.error() == rhi::CommandListCreateError::IsolatedBindingBudgetExceeded
        ? E::BudgetExceeded : E::CaptureFailed);
  std::array<std::vector<std::uint8_t>, 2> pngs;
  const auto& material = *basis.target.material;
  const auto& factor = material.baseColorFactor();
  if (const auto error = captureMaterialData(extent, basis.camera, basis.target, std::move(pipeline.value()),
          material.sampledTexture(), factor, format, pngs[1], observation.pixel)) return R::Err(*error);
  if (const auto error = captureNormalFrames(extent, basis.camera, std::span(&basis.normal, 1),
          std::span(pngs).first(1), config)) return R::Err(*error);
  if (!saveDiagnosticOutputs(request.paths, pngs)) return R::Err(E::CaptureFailed);
  connection::FrameData alpha{};
  alpha.view = basis.camera.view;
  alpha.projection = basis.camera.projection;
  alpha.drawItemCount = 1;
  return R::Ok({observation, request.target, texture->guid, factor[3],
      {detail::toFrameData(basis.normal.lighting, basis.camera, basis.normal.items.size(),
                          basis.normal.camera.camera.exposureCompensationEv), alpha},
      {connection::CapturedImage{request.paths[0], extent.width, extent.height},
       connection::CapturedImage{request.paths[1], extent.width, extent.height}}});
}

connection::MaterialDiagnosticResult RuntimeApplication::captureMaterialDiagnostic(
    const connection::MaterialDiagnosticRequest& request, const asset_system::AssetCatalog& catalog,
    const BootstrapConfig& config, const std::filesystem::path& shaderDirectory) {
  using E = connection::RenderLookCaptureError;
  using R = connection::MaterialDiagnosticResult;
  if (const auto error = checkCaptureAdmission(request.extent, request.generation, request.paths)) return R::Err(*error);
  const rhi::Extent2D extent{request.extent.width, request.extent.height};
  auto resolved = resolveMaterialDiagnostic(request.target, request.viewport, request.camera, extent, catalog);
  if (resolved.isErr()) return R::Err(resolved.error());
  auto& basis = resolved.value();
  const auto* texture = catalog.find(basis.recipe->textureAsset);
  if (!texture || texture->type != asset_system::CatalogAssetType::Texture) return R::Err(E::Unavailable);
  const auto vertex = readDiagnosticSpirv(shaderDirectory / "base_color_diagnostic.vert.spv");
  const auto fragment = readDiagnosticSpirv(shaderDirectory / "base_color_diagnostic.frag.spv");
  if (!vertex || !fragment) return R::Err(E::Unavailable);
  auto pipeline = device_->createPipeline({
      .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
      .vertexInputLayout = {asset_system::kMeshArtifactVertexStrideBytes,
          {{0, asset_system::kMeshArtifactPositionOffsetBytes, rhi::VertexAttributeFormat::Float3},
           {1, asset_system::kMeshArtifactUv0OffsetBytes, rhi::VertexAttributeFormat::Float2}}},
      .colorFormat = rhi::Format::Rgba8Srgb, .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = sizeof(Mat4), .sampledTextureBindingCount = 1,
      .isolatedBindingsOnly = true});
  if (pipeline.isErr()) return R::Err(E::CaptureFailed);
  const std::array bindings{pipeline.value().get()};
  const auto check = device_->checkIsolatedBindings(bindings);
  if (check.isErr())
    return R::Err(check.error() == rhi::CommandListCreateError::IsolatedBindingBudgetExceeded
        ? E::BudgetExceeded : E::CaptureFailed);
  std::array<std::vector<std::uint8_t>, 2> pngs;
  if (const auto error = captureNormalFrames(extent, basis.camera, std::span(&basis.normal, 1), std::span(pngs).first(1), config))
    return R::Err(*error);
  const auto& material = *basis.target.material;
  if (const auto error = captureMaterialData(extent, basis.camera, basis.target, std::move(pipeline.value()),
          material.sampledTexture(), material.baseColorFactor(), rhi::Format::Rgba8Srgb, pngs[1]))
    return R::Err(*error);
  if (!saveLookPair(request.paths, pngs)) return R::Err(E::CaptureFailed);
  const auto& factor = material.baseColorFactor();
  connection::FrameData baseColor{};
  baseColor.view = basis.camera.view;
  baseColor.projection = basis.camera.projection;
  baseColor.drawItemCount = 1;
  return R::Ok({request.document, request.apply, request.generation, request.target, texture->guid,
      {factor[0], factor[1], factor[2]},
      {detail::toFrameData(basis.normal.lighting, basis.camera, basis.normal.items.size(),
                          basis.normal.camera.camera.exposureCompensationEv), std::move(baseColor)},
      {connection::CapturedImage{request.paths[0], extent.width, extent.height},
       connection::CapturedImage{request.paths[1], extent.width, extent.height}}});
}

connection::NormalRoughnessDiagnosticResult RuntimeApplication::captureNormalRoughnessDiagnostic(
    const connection::NormalRoughnessDiagnosticRequest& request, const asset_system::AssetCatalog& catalog,
    const BootstrapConfig& config, const std::filesystem::path& shaderDirectory) {
  using E = connection::RenderLookCaptureError;
  using R = connection::NormalRoughnessDiagnosticResult;
  if (const auto error = checkCaptureAdmission(request.extent, request.generation, request.paths)) return R::Err(*error);
  const rhi::Extent2D extent{request.extent.width, request.extent.height};
  auto resolved = resolveMaterialDiagnostic(request.target, request.viewport, request.camera, extent, catalog);
  if (resolved.isErr()) return R::Err(resolved.error());
  auto& basis = resolved.value();
  const auto& material = *basis.target.material;
  const std::array textures{material.normalMapTexture(), material.metallicRoughnessMap()};
  const std::array ids{basis.recipe->normalMapTexture, basis.recipe->metallicRoughnessMap};
  std::array<std::optional<asset_system::AssetGuid>, 2> mapGuids;
  std::array<std::unique_ptr<rhi::Pipeline>, 2> pipelines;
  constexpr auto format = rhi::Format::Rgba8Unorm;
  for (std::size_t i = 0; i < pipelines.size(); ++i) {
    const bool bound = ids[i] != 0;
    if (bound != (textures[i] != nullptr)) return R::Err(E::Unavailable);
    if (bound) {
      const auto* record = catalog.find(ids[i]);
      if (!record || record->type != asset_system::CatalogAssetType::Texture) return R::Err(E::Unavailable);
      mapGuids[i] = record->guid;
    }
    std::string name = i == 0 ? "normal_roughness_shading_normal" : "normal_roughness_roughness";
    if (bound) name += "_map";
    const auto vertex = readDiagnosticSpirv(shaderDirectory / (name + ".vert.spv"));
    const auto fragment = readDiagnosticSpirv(shaderDirectory / (name + ".frag.spv"));
    if (!vertex || !fragment) return R::Err(E::Unavailable);
    using Attr = rhi::VertexAttributeFormat;
    using namespace asset_system;
    rhi::VertexInputLayout layout{kMeshArtifactVertexStrideBytes,
        {{0, kMeshArtifactPositionOffsetBytes, Attr::Float3}}};
    if (bound) layout.attributes.push_back({1, kMeshArtifactUv0OffsetBytes, Attr::Float2});
    if (i == 0) {
      layout.attributes.push_back({2, kMeshArtifactNormalOffsetBytes, Attr::Float3});
      if (bound) layout.attributes.push_back({3, kMeshArtifactTangentOffsetBytes, Attr::Float4});
    }
    auto pipeline = device_->createPipeline({
        .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
        .vertexInputLayout = std::move(layout), .colorFormat = format, .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = sizeof(Mat4), .sampledTextureBindingCount = bound ? 1u : 0u,
        .isolatedBindingsOnly = true});
    if (pipeline.isErr()) return R::Err(E::CaptureFailed);
    const std::array bindings{pipeline.value().get()};
    const auto check = device_->checkIsolatedBindings(bindings);
    if (check.isErr())
      return R::Err(check.error() == rhi::CommandListCreateError::IsolatedBindingBudgetExceeded
          ? E::BudgetExceeded : E::CaptureFailed);
    pipelines[i] = std::move(pipeline.value());
  }
  const float factor = material.roughnessFactor();
  std::array<std::vector<std::uint8_t>, 3> pngs;
  if (const auto error = captureNormalFrames(extent, basis.camera, std::span(&basis.normal, 1),
          std::span(pngs).first(1), config)) return R::Err(*error);
  for (std::size_t i = 0; i < pipelines.size(); ++i) {
    if (const auto error = captureMaterialData(extent, basis.camera, basis.target, std::move(pipelines[i]),
            textures[i], {factor, 0, 0, 0}, format, pngs[i + 1])) return R::Err(*error);
  }
  if (!saveDiagnosticOutputs(request.paths, pngs)) return R::Err(E::CaptureFailed);
  connection::FrameData diagnostic{};
  diagnostic.view = basis.camera.view;
  diagnostic.projection = basis.camera.projection;
  diagnostic.drawItemCount = 1;
  connection::NormalRoughnessDiagnosticTriplet result{
      request.document, request.apply, request.generation, request.target, mapGuids[0], mapGuids[1], factor,
      {detail::toFrameData(basis.normal.lighting, basis.camera, basis.normal.items.size(),
           basis.normal.camera.camera.exposureCompensationEv), diagnostic, diagnostic}, {}};
  for (std::size_t i = 0; i < result.images.size(); ++i)
    result.images[i] = {request.paths[i], extent.width, extent.height};
  return R::Ok(std::move(result));
}

connection::MetallicEnvironmentDiagnosticResult RuntimeApplication::captureMetallicEnvironmentDiagnostic(
    const connection::MetallicEnvironmentDiagnosticRequest& request, const asset_system::AssetCatalog& catalog,
    const BootstrapConfig& config, const std::filesystem::path& shaderDirectory) {
  using E = connection::RenderLookCaptureError;
  using R = connection::MetallicEnvironmentDiagnosticResult;
  if (const auto error = checkCaptureAdmission(request.extent, request.generation, request.paths)) return R::Err(*error);
  const rhi::Extent2D extent{request.extent.width, request.extent.height};
  auto resolved = resolveMaterialDiagnostic(request.target, request.viewport, request.camera, extent, catalog,
                                             asset_system::MaterialAlphaMode::Opaque, true);
  if (resolved.isErr()) return R::Err(resolved.error());
  auto& basis = resolved.value();
  const auto& material = *basis.target.material;
  if (basis.normal.items[*basis.drawOrdinal].material != &material) return R::Err(E::TargetChanged);
  const auto* packed = material.metallicRoughnessMap();
  const auto* ao = material.occlusionMap();
  const bool normal = material.normalMapTexture() != nullptr;
  std::optional<asset_system::AssetGuid> packedMap;
  if ((basis.recipe->metallicRoughnessMap != 0) != (packed != nullptr) ||
      (basis.recipe->normalMapTexture != 0) != normal) return R::Err(E::Unavailable);
  if (packed) {
    const auto* record = catalog.find(basis.recipe->metallicRoughnessMap);
    if (!record || record->type != asset_system::CatalogAssetType::Texture) return R::Err(E::Unavailable);
    packedMap = record->guid;
  }

  const auto environment = sceneEnvironment();
  const bool ibl = material.environmentBinding() == renderer::MaterialEnvironmentBinding::Ibl;
  // Spec 0288 / ADR 0325: packed MR-only recipes under IBL bind the 1x1 white
  // defaultEmissiveTexture as neutral AO when no authored occlusion map exists.
  const bool expectsNeutralAo = environment.enabled && packed != nullptr && basis.recipe->occlusionMap == 0 &&
                                ao == defaultEmissiveTexture_.get();
  const bool expectsIbl = environment.enabled && (!packed || basis.recipe->occlusionMap != 0 || expectsNeutralAo);
  if (environment.enabled != environmentLightingResources_.has_value() ||
      ibl != expectsIbl || (ibl && ((basis.recipe->occlusionMap != 0 || expectsNeutralAo) != (ao != nullptr))))
    return R::Err(E::Unavailable);

  const std::string_view numeric = packed ? "metallic_map" : "metallic";
  const auto vertex = readDiagnosticSpirv(shaderDirectory / (std::string(numeric) + ".vert.spv"));
  const auto fragment = readDiagnosticSpirv(shaderDirectory / (std::string(numeric) + ".frag.spv"));
  if (!vertex || !fragment) return R::Err(E::Unavailable);
  constexpr auto format = rhi::Format::Rgba8Unorm;
  rhi::VertexInputLayout numericLayout{asset_system::kMeshArtifactVertexStrideBytes,
      {{0, asset_system::kMeshArtifactPositionOffsetBytes, rhi::VertexAttributeFormat::Float3}}};
  if (packed) numericLayout.attributes.push_back(
      {1, asset_system::kMeshArtifactUv0OffsetBytes, rhi::VertexAttributeFormat::Float2});
  auto pipeline = device_->createPipeline({
      .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
      .vertexInputLayout = std::move(numericLayout), .colorFormat = format, .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = sizeof(Mat4), .sampledTextureBindingCount = packed ? 1u : 0u,
      .isolatedBindingsOnly = true});
  if (pipeline.isErr()) return R::Err(E::CaptureFailed);
  const std::array bindings{pipeline.value().get()};
  const auto check = device_->checkIsolatedBindings(bindings);
  if (check.isErr()) return R::Err(check.error() == rhi::CommandListCreateError::IsolatedBindingBudgetExceeded
      ? E::BudgetExceeded : E::CaptureFailed);

  std::array<std::vector<std::uint8_t>, 3> pngs;
  std::array variants{std::move(basis.normal), detail::CaptureVariant{}};
  std::unique_ptr<renderer::Material> controlMaterial;
  if (ibl) {
    if (!renderPipeline_) return R::Err(E::Unavailable);
    const auto& shaders = renderPipeline_->shaders();
    const auto& pbrPair = normal ? shaders.pbrIblNormalMap : shaders.pbrIbl;
    const auto& quietFrag = normal
        ? (ao ? (packed ? shaders.occlusionNormalPackedFragmentSpirv : shaders.occlusionNormalFragmentSpirv)
              : pbrPair.fragmentSpirv)
        : (ao ? (packed ? shaders.occlusionPackedFragmentSpirv : shaders.occlusionFragmentSpirv)
              : pbrPair.fragmentSpirv);
    if (quietFrag.empty()) return R::Err(E::Unavailable);
    const std::array<rhi::SpecializationConstant, 1> omitSpecularSpec = {
        rhi::SpecializationConstant{.constantId = 0, .value = 1U}};
    auto isolated = device_->createPipeline({
        .vertexShader = {pbrPair.vertexSpirv.data(), pbrPair.vertexSpirv.size()},
        .fragmentShader = {quietFrag.data(), quietFrag.size()},
        .vertexInputLayout = pbrPair.layout,
        .colorFormat = rhi::HdrFormat::Rgba16Float, .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = sampledTextureBindingCountFor(basis.recipe->kind, true, normal) +
                                      (packed ? 1u : 0u) + (ao ? 1u : 0u),
        .isolatedBindingsOnly = true,
        .fragmentSpecializationConstants = omitSpecularSpec});
    if (isolated.isErr()) return R::Err(E::CaptureFailed);

    controlMaterial = std::make_unique<renderer::Material>(std::move(isolated.value()), material.pushConstantLayout(),
        material.sampledTexture(), material.sampler(), material.baseColorFactor(), material.metallicFactor(),
        material.roughnessFactor(), material.environmentBinding(), material.normalMapTexture(), 0.0f, 0.0f,
        std::array<float, 3>{}, 0.0f, 0.0f, 0.0f, material.emissiveFactor(), material.alphaMode(),
        material.alphaCutoff(), material.emissiveTexture(), packed, ao, material.mirrorBackfaceNormal());
    variants[1] = variants[0];
    variants[1].items[*basis.drawOrdinal].material = controlMaterial.get();
    variants[1].items[*basis.drawOrdinal].omitEnvironmentSpecular = true;
    variants[1].originalShadowCasters = variants[0].items;
  }
  const std::size_t shadedCount = ibl ? 2 : 1;
  if (const auto error = captureNormalFrames(extent, basis.camera, std::span(variants).first(shadedCount),
      std::span(pngs).first(shadedCount), config, std::move(controlMaterial))) return R::Err(*error);
  if (!ibl) pngs[1] = pngs[0];

  const float factor = material.metallicFactor();
  if (const auto error = captureMaterialData(extent, basis.camera, basis.target,
          std::move(pipeline.value()), packed, {factor, 0, 0, 0}, format, pngs[2])) return R::Err(*error);
  if (!saveDiagnosticOutputs(request.paths, pngs)) return R::Err(E::CaptureFailed);
  const auto& ordinary = variants[0];
  const auto frame = detail::toFrameData(ordinary.lighting, basis.camera, ordinary.items.size(),
      ordinary.camera.camera.exposureCompensationEv);
  connection::FrameData metallic{};
  metallic.view = basis.camera.view;
  metallic.projection = basis.camera.projection;
  metallic.drawItemCount = 1;
  connection::MetallicEnvironmentDiagnosticTriplet result{
      request.document, request.apply, request.generation, request.target, packedMap, factor, ibl, environment.asset,
      {frame, frame, std::move(metallic)}, {}};
  for (std::size_t i = 0; i < result.images.size(); ++i)
    result.images[i] = {request.paths[i], extent.width, extent.height};
  return R::Ok(std::move(result));
}

// Plan 0055 P8: the DrawItems runFrame() hands drawFrame() -- the same
// resolution, in the same order, against the same resources -- rebuilt
// between frames. This duplicates runFrame()'s DrawItem walk rather than
// refactoring it out (runFrame() changes in exactly one line, P7); the frame
// data equality and image determinism tests pin the two together, and a
// change to one must be made to both. Between frames every material the last
// frame realized is published, so there are no per-frame candidates; and
// nothing is logged (the frame already did).
std::vector<DrawItem> RuntimeApplication::assembleCaptureDrawItems(
    const std::vector<RenderableExtractionInput>& renderables,
    std::optional<std::size_t>* trackedOrdinal) const {
  const auto inputOrdinal = trackedOrdinal ? std::exchange(*trackedOrdinal, std::nullopt) : std::nullopt;
  std::vector<atlantis::asset_system::AssetId> knownMeshAssetIds;
  knownMeshAssetIds.reserve(meshResourceMap_.size());
  for (const auto& [assetId, mesh] : meshResourceMap_) knownMeshAssetIds.push_back(assetId);
  std::vector<atlantis::asset_system::AssetId> knownMaterialIds;
  knownMaterialIds.reserve(materialResourceMap_.size());
  for (const auto& [assetId, material] : materialResourceMap_) knownMaterialIds.push_back(assetId);

  std::vector<DrawItem> drawItems;
  const auto appendDrawItems = [&]<bool selectReceiver>() {
    for (const RenderableExtractionInput& renderable : renderables) {
      if (resolveMeshAsset(renderable.renderable.meshAsset, knownMeshAssetIds).isErr()) continue;
      const atlantis::renderer::Material* resolvedMaterial = fallbackMaterial_.get();
      if (const auto& materialAsset = renderable.renderable.materialAsset; materialAsset.has_value()) {
        if (resolveMaterialAsset(*materialAsset, knownMaterialIds).isErr()) continue;
        const auto materialDataIt = materialDataMap_.find(*materialAsset);
        if (materialDataIt == materialDataMap_.end()) continue;  // runFrame() CHECKs this never happens
        if ((materialDataIt->second.kind == atlantis::asset_system::MaterialKind::LitTextured ||
             materialDataIt->second.kind == atlantis::asset_system::MaterialKind::PbrDirectLit) &&
            checkInvertibleNormalTransform(renderable.worldMatrix).isErr()) {
          continue;  // runFrame()'s skip (ADR-0134 D2)
        }
        const auto it = materialResourceMap_.find(*materialAsset);
        if (it == materialResourceMap_.end()) continue;
        resolvedMaterial = it->second.get();
      }
      DrawItem item;
      item.mesh = &resolveMeshForEntity(renderable.entity, renderable.renderable.meshAsset);
      if constexpr (selectReceiver) item.planarReceiver = isPlanarReceiver(renderable);
      item.material = resolvedMaterial;
      item.objectToWorld = renderable.worldMatrix;
      if (animationHost_.jointPaletteBuffer() != nullptr) {
        const EntitySkinBinding skinBinding = animationHost_.skinBindingForEntity(renderable.entity);
        item.skinBuffer = skinBinding.skinBuffer;
        item.skinJointPaletteOffset = skinBinding.jointPaletteOffset;
      }
      if (lodHost_.hasGroups()) {
        item.lodGroup = lodHost_.findGroup(renderable.renderable.meshAsset);
      }
      if (windHost_.hasProfiles()) {
        windHost_.attachToDrawItem(renderable.renderable.meshAsset, item, &lodHost_);
      }
      if (item.skinBuffer == nullptr &&
          resolvedMaterial->alphaMode() != renderer::MaterialAlphaMode::Blend &&
          resolvedMaterial->alphaMode() != renderer::MaterialAlphaMode::Additive) {
        item.dynamicBodyId =
            (static_cast<std::uint64_t>(renderable.entity.generation() & 0xFFFFFFFFULL) << 32U) |
            (static_cast<std::uint64_t>(renderable.entity.index()) + 1ULL);
      }
      if (!entityEmissiveOverrides_.empty()) {
        if (const auto oit = entityEmissiveOverrides_.find(renderable.entity); oit != entityEmissiveOverrides_.end()) {
          item.emissiveOverride = oit->second;
          item.hasEmissiveOverride = true;
        }
      }
      if (!item.hasEmissiveOverride && renderable.renderable.emissiveOverride) {
        item.emissiveOverride = renderable.renderable.emissiveColor;
        item.hasEmissiveOverride = true;
      }
      if (inputOrdinal && &renderable == &renderables[*inputOrdinal]) *trackedOrdinal = drawItems.size();
      drawItems.push_back(item);
    }
  };
  if (planarReceiver_) {
    appendDrawItems.template operator()<true>();
  } else {
    appendDrawItems.template operator()<false>();
  }
  return drawItems;
}

atlantis::Result<connection::FrameData, connection::ControlError> RuntimeApplication::captureFrameData() {
  using ResultT = atlantis::Result<connection::FrameData, connection::ControlError>;
  // A frame has drawn only once the window-sized targets exist.
  if (!scene_ || !liveView_.lastSeenExtent.has_value() || !fallbackMaterial_) {
    return ResultT::Err(connection::ControlError::NotRendering);
  }
  std::optional<ActiveCameraInput> activeCamera = collectActiveCamera(*scene_);
  if (!activeCamera.has_value()) return ResultT::Err(connection::ControlError::NotRendering);
  // Plan 0062 P4 (Spec 0062 ruling Q3, F-a): the camera the frame drew.
  if (overlay_ || controlCamera_) activeCamera = viewportFrameCamera(*activeCamera);
  const atlantis::rhi::Extent2D extent = *liveView_.lastSeenExtent;
  const float aspect =
      extent.height != 0 ? static_cast<float>(extent.width) / static_cast<float>(extent.height) : 1.0f;
  const auto camera = extractCameraMatrices(activeCamera->worldMatrix, activeCamera->camera.fovYRadians,
                                            activeCamera->camera.nearZ, activeCamera->camera.farZ, aspect);
  const auto lightInputs =
      inactiveEntities_.empty()
          ? collectLights(*scene_, localShadowLight_)
          : collectLights(*scene_, localShadowLight_, [this](auto entity) { return !isEntityInactive(entity); });
  auto lighting = extractFrameLightingData(lightInputs);
  if (camera.isErr() || lighting.isErr()) return ResultT::Err(connection::ControlError::NotRendering);
  LocalLightSpotData captureSpotData{};
  const std::array<float, 3> captureCamPos{
      activeCamera->worldMatrix[12], activeCamera->worldMatrix[13], activeCamera->worldMatrix[14]};
  lightHost_.mergeIntoFrameLighting(lighting.value(), captureSpotData, captureCamPos);
  FogData captureFog{};
  lightHost_.applyAtmosphereOverride(lighting.value(), captureFog);
  const auto activeRenderables =
      inactiveEntities_.empty()
          ? collectRenderables(*scene_)
          : collectVisibleRenderables(*scene_, [this](auto entity) { return !isEntityInactive(entity); });
  const auto drawItems = assembleCaptureDrawItems(activeRenderables);
  return ResultT::Ok(detail::toFrameData(lighting.value(), camera.value(), drawItems.size(),
                                        activeCamera->camera.exposureCompensationEv));
}

// Plan 0055 P8 (ADR-0106 D5, ruling Q2 C2): the world as the last frame drew
// it, rendered once more -- into an OffscreenTarget of the presentation's
// extent and format, so the existing output-transform Pipeline and the
// window-sized depth, HDR and bloom targets are reused as they are -- then
// read back (ADR-0040) and written as PNG. Between frames, after waitIdle();
// one extra render, on capture only. The camera uniform is rewritten as
// runFrame() writes it (a frame that drew nothing -- minimized -- leaves it
// stale); the draw arguments are assembled as runFrame() assembles them.
// Duplicated, not refactored out of runFrame() (P7): the frame-data equality
// and image determinism tests pin the two together.
atlantis::Result<connection::CapturedImage, connection::ControlError> RuntimeApplication::captureImage(
    const std::string& path, const std::optional<connection::ViewportOverlay>& overlay) {
  using ResultT = atlantis::Result<connection::CapturedImage, connection::ControlError>;
  using atlantis::rhi::ResourceState;
  if (!scene_ || !device_ || (!presentation_ && !headlessOffscreen_) || !renderPipeline_ ||
      !lastSeenFormat_.has_value() || !liveView_.lastSeenExtent.has_value() || !liveView_.depthTexture ||
      !liveView_.hdrColorTarget || !fallbackMaterial_ || environmentData_.has_value()) {
    return ResultT::Err(connection::ControlError::NotRendering);
  }
  atlantis::rhi::Pipeline* outputTransformPipeline = renderPipeline_->outputTransformPipelineFor(*lastSeenFormat_);
  if (outputTransformPipeline == nullptr) return ResultT::Err(connection::ControlError::NotRendering);
  const atlantis::rhi::Extent2D extent = *liveView_.lastSeenExtent;

  // The camera uniform, as runFrame() writes it (the SH9 tail is the
  // realized environment's, unchanged since its first frame).
  std::optional<ActiveCameraInput> activeCamera = collectActiveCamera(*scene_);
  if (!activeCamera.has_value()) return ResultT::Err(connection::ControlError::NotRendering);
  // Plan 0062 P4 (Spec 0062 ruling Q3, F-a): the camera the frame drew.
  if (overlay_ || controlCamera_) activeCamera = viewportFrameCamera(*activeCamera);
  const auto activeEffects = toRendererEffects(activeCamera->camera, nullptr, blackSkyBackground_);
  const bool activeLensOn = activeCamera->camera.lens.active();
  const std::optional<renderer::LensOutput> activeLens =
      activeLensOn ? std::optional(renderer::LensOutput{
                         .vignetteIntensity = activeCamera->camera.lens.vignetteIntensity,
                         .vignetteSmoothness = activeCamera->camera.lens.vignetteSmoothness,
                         .vignetteRoundness = activeCamera->camera.lens.vignetteRoundness,
                         .vignetteRounded = activeCamera->camera.lens.vignetteRounded == world::VignetteRoundedSwitch::On,
                         .chromaticAberrationIntensity = activeCamera->camera.lens.chromaticAberrationIntensity,
                     })
                   : std::nullopt;
  std::optional<renderer::ShadowGradeOutput> shadowGrade;
  if (activeCamera->camera.shadowGrade.active()) {
    shadowGrade = renderPipeline_->prepareShadowGradeOutput(*lastSeenFormat_, activeEffects.shadowGrade, activeLensOn);
    if (!shadowGrade) return ResultT::Err(connection::ControlError::CaptureFailed);
  }
  const float aspect =
      extent.height != 0 ? static_cast<float>(extent.width) / static_cast<float>(extent.height) : 1.0f;
  const auto camera = extractCameraMatrices(activeCamera->worldMatrix, activeCamera->camera.fovYRadians,
                                            activeCamera->camera.nearZ, activeCamera->camera.farZ, aspect);
  float shadowDepthOffset = 0.0f;
  float shadowWidth = 16.0f;
  float shadowCascadeDistance = 0.0f;
  const auto lightInputs =
      inactiveEntities_.empty()
          ? collectLights(*scene_, localShadowLight_)
          : collectLights(*scene_, localShadowLight_, [this](auto entity) { return !isEntityInactive(entity); });
  auto lighting = extractFrameLightingData(lightInputs, &shadowDepthOffset, &shadowWidth,
                                           &shadowCascadeDistance);
  if (camera.isErr() || lighting.isErr()) return ResultT::Err(connection::ControlError::NotRendering);
  const auto screenshotCamPos = extractCameraWorldPosition(activeCamera->worldMatrix);
  FogData screenshotFog = extractFogData(activeCamera->camera.fog);
  lightHost_.applyAtmosphereOverride(lighting.value(), screenshotFog);
  LocalLightSpotData screenshotSpotData{};
  lightHost_.mergeIntoFrameLighting(lighting.value(), screenshotSpotData,
                                    {screenshotCamPos.x, screenshotCamPos.y, screenshotCamPos.z});
  const VegetationWindData screenshotWindData = windHost_.toUniformData();
  const std::optional<renderer::FrameWindParams> screenshotFrameWind =
      windHost_.isWindActive() ? std::optional(windHost_.toFrameWindParams()) : std::nullopt;
  animationHost_.syncSocketAttachments(*scene_);
  const auto collectActiveSceneRenderables = [&]() {
    return inactiveEntities_.empty()
               ? collectRenderables(*scene_)
               : collectVisibleRenderables(*scene_, [this](auto entity) { return !isEntityInactive(entity); });
  };

#ifdef ATLANTIS_DEFERRED_FRAME
  const bool allowDeferredGiCapture = (renderPathRequest_ == RenderPath::Deferred);
#else
  const bool allowDeferredGiCapture = false;
#endif
  if ((allowDeferredGiCapture &&
       (diffuseGiMode_ != DiffuseGiMode::Legacy || specularGiMode_ != SpecularGiMode::Off)) ||
      (!allowDeferredGiCapture && diffuseGiMode_ == DiffuseGiMode::ProbeWorld)) {
    // Spec 0269 / ADR 0306 D4 & Spec 0345: reuse liveView_'s Deferred/Forward Probe GI resources directly.
    if (device_->waitIdle().isErr()) {
      lifecycle_.markFailed();
      return ResultT::Err(connection::ControlError::CaptureFailed);
    }
    const auto activeSceneRenderables = collectActiveSceneRenderables();
    lightHost_.mergeAreaLights(lightInputs, mergedAreaLightsScratch_);
    syncDynamicDiffuseGi(activeSceneRenderables, /*waitForCompletion=*/true);
    maybeScrollDiffuseGiVolume(activeCamera->worldMatrix, /*waitForCompletion=*/true);
    const bool hasSkinnedAnimators = animationHost_.hasSkinnedAnimators();
    atlantis::rhi::Buffer* skinJointPaletteBuffer = animationHost_.prepareGpuPalette(*device_);
    if (skinJointPaletteBuffer == nullptr && hasSkinnedAnimators) {
      return ResultT::Err(connection::ControlError::CaptureFailed);
    }
    auto drawItems = assembleCaptureDrawItems(activeSceneRenderables);
    const bool hasDirectionalLight = lighting.value().directionalLightCount > 0;
    std::uint64_t cameraIdentity = 0;
    if (activeCameraEntity_) {
      cameraIdentity = 14695981039346656037ULL;
      cameraIdentity = (cameraIdentity ^ activeCameraEntity_->index()) * 1099511628211ULL;
      cameraIdentity = (cameraIdentity ^ activeCameraEntity_->generation()) * 1099511628211ULL;
      if (cameraIdentity == 0) cameraIdentity = 1;
    }
    const auto camWorldPos = extractCameraWorldPosition(activeCamera->worldMatrix);
    std::optional<renderer::PlanarSurface> planarSurface;
    if (planarReceiver_) planarSurface = toRendererPlanarSurface(planarReceiver_->surface);
    const bool captureHasEnv = environmentLightingResources_.has_value();
    populateAreaLightGpuScratch();
    const auto captureLightingChange = trackDiffuseGiLightingChange(
        lighting.value(), screenshotSpotData, captureHasEnv && !blackSkyBackground_);
    auto captureEffects = toRendererEffects(activeCamera->camera, lookLutTexture_.get(), blackSkyBackground_,
                                            diffuseGiMode_, specularGiMode_,
                                            renderer::ViewContactShadowSettings{
                                                lightHost_.contactShadows().strength,
                                                lightHost_.contactShadows().lengthMeters,
                                                lightHost_.contactShadows().thicknessMeters,
                                                lightHost_.contactShadows().distanceScale,
                                            },
                                            giQualityTier_.value_or(GiQualityTier::High));
    captureEffects.waterWetness = waterHost_.primaryWetnessState();
    const ColorGradingSettings& cgCap = lightHost_.colorGrading();
    captureEffects.colorGrading = renderer::ViewColorGradingSettings{
        .toneMapOperator = static_cast<renderer::ToneMapOperator>(cgCap.toneMapOperator),
        .exposureBiasEv = cgCap.exposureBiasEv,
        .contrast = cgCap.contrast,
        .saturation = cgCap.saturation,
        .temperature = cgCap.temperature,
        .tint = cgCap.tint,
        .agxPunchy = cgCap.agxPunchy,
        .liftRgb = cgCap.liftRgb,
        .gammaRgb = cgCap.gammaRgb,
        .gainRgb = cgCap.gainRgb,
    };
    captureEffects.giDebugView = giDebugView_;
    captureEffects.volumetricFog = toRendererVolumetricFog(lightHost_.volumetricFog());
    // Force deterministic single-frame evaluation during capture without mutating live temporal history.
    captureEffects.volumetricFog.temporalBlend = 0.0f;
    const renderer::LiveViewPrepareInput prepInput{
        .extent = extent,
        .targetFormat = *lastSeenFormat_,
        .renderPathRequest = renderPathRequest_,
        .camera = toRendererCameraState(camera.value(), activeCamera->worldMatrix, camWorldPos),
        .effects = captureEffects,
        .hasEnvironment = captureHasEnv,
        .hasDirectionalLight = hasDirectionalLight,
        .localShadowLight = toRendererLocalShadowLight(lighting.value()),
        .planarSurface = planarSurface ? &*planarSurface : nullptr,
        .drawItems = drawItems,
        .sceneGeneration = sceneGeneration_,
        .cameraIdentity = cameraIdentity,
        .enableDeferredPath = allowDeferredGiCapture,
        .allowPlanar = true,
        .preserveSampleableDepth = decalHost_.hasDecals() || waterHost_.hasWaterSurfaces() ||
                                   vfxHost_.needsSampleableDepth() || lightHost_.hasVolumetricFog(),
        .diffuseGiSurfaceCache = (diffuseGiSurfaceCache_ && !diffuseGiSurfaceCache_->bomWords.empty())
                                     ? &*diffuseGiSurfaceCache_
                                     : nullptr,
        .diffuseGiLightingChange = captureLightingChange,
        .diffuseGiAreaLights = areaLightGpuScratch_,
        .diffuseGiFarFieldLighting = makeFarFieldLighting(
            lighting.value(), environmentLightingResources_ ? &environmentLightingResources_->irradianceSh : nullptr),
        .hasVfxParticles = vfxHost_.hasVisibleParticles(),
    };
    const renderer::PreparedLiveView prepared = renderPipeline_->prepareLiveView(liveView_, prepInput);
    if (prepared.fatalMaterialRestoreFailure || prepared.shadowGradeFailed) {
      if (prepared.fatalMaterialRestoreFailure) lifecycle_.markFailed();
      return ResultT::Err(connection::ControlError::CaptureFailed);
    }
    if (!prepared.localShadowActive) lighting.value().localShadowPointSlot = 0;

    std::unique_ptr<rhi::ShadowMap> cascadeShadowAtlas;
    std::uint32_t cascadeTileSize = 0;
    renderer::MaskShadowCasterCache captureMaskCasters;
    std::vector<rhi::Pipeline*> captureMaskPipelines;
    std::optional<renderer::DirectionalShadowCascadeInput> directionalCascades;
    DirectionalShadowCascadeData cascadeData{};
    if (hasDirectionalLight && shadowCascadeDistance > 0.0f) {
      auto [atlas, tileSize] = renderPipeline_->createDirectionalCascadeAtlas("deferred-gi-capture-cascade");
      cascadeShadowAtlas = std::move(atlas);
      cascadeTileSize = tileSize;
      if (cascadeShadowAtlas && cascadeTileSize > 0 &&
          renderPipeline_->prepareDirectionalCascadePipelines(captureMaskCasters, drawItems, captureMaskPipelines)) {
        const auto& gpuDir = lighting.value().directionalLights[0].direction;
        cascadeData = computeDirectionalShadowCascades(
            camera.value(), Vec3{gpuDir[0], gpuDir[1], gpuDir[2]}, shadowCascadeDistance, cascadeTileSize);
        if (lightHost_.surfaceRealism().shadowSoftnessTan > 0.0f) {
          cascadeData.params[2] = lightHost_.surfaceRealism().shadowSoftnessTan;
          cascadeData.params[3] = lightHost_.surfaceRealism().shadowMaxPenumbraTexels;
        }
        lighting.value().directionalShadowCascadeCount = kDirectionalShadowCascadeCount;
        directionalCascades.emplace(renderer::DirectionalShadowCascadeInput{
            .atlas = *cascadeShadowAtlas,
            .opaquePipeline = *renderPipeline_->localShadowCaster(),
            .cascadeViewProjections = {cascadeData.viewProjection[0], cascadeData.viewProjection[1],
                                       cascadeData.viewProjection[2], cascadeData.viewProjection[3]},
            .tileSize = cascadeTileSize,
            .maskPipelinesByDrawItem = captureMaskPipelines,
        });
      } else {
        lighting.value().directionalShadowCascadeCount = 0;
      }
    }

    auto* cameraData = static_cast<float*>(cameraBuffer_->mappedData());
    std::memcpy(cameraData + 0, prepared.beautyCamera.view.data(), sizeof(float) * 16);
    std::memcpy(cameraData + 16, prepared.beautyCamera.projection.data(), sizeof(float) * 16);
    *reinterpret_cast<FrameLightingData*>(cameraData + 32) = lighting.value();
    *reinterpret_cast<CameraWorldPositionData*>(cameraData + kCameraUniformWorldPositionOffsetBytes / sizeof(float)) =
        camWorldPos;
    SkyAtmosphereData screenshotSkyData = toGpuSkyAtmosphereData(lightHost_.skyAtmosphere());
    screenshotSkyData.cloudParams1[3] = lightHost_.surfaceRealism().foliageTranslucency;
    if (lightHost_.skyAtmosphere().enabled && lightHost_.skyAtmosphere().driveAmbientSh) {
      writeEnvironmentIrradianceSh(
          std::span<float, 36>(cameraData + kCameraUniformIrradianceShOffsetBytes / sizeof(float), 36),
          &lightHost_.resolveProceduralSkyIrradianceSh(lighting.value()));
    }
    std::memcpy(cameraData + kCameraUniformShadowCascadeOffsetBytes / sizeof(float), &cascadeData, sizeof(cascadeData));
    Mat4 lightSpaceView = identityMatrix();
    Mat4 lightSpaceProjection = identityMatrix();
    if (hasDirectionalLight) {
      const auto& gpuDir = lighting.value().directionalLights[0].direction;
      const CameraMatrices ls =
          computeShadowLightSpaceMatrices(Vec3{gpuDir[0], gpuDir[1], gpuDir[2]}, shadowDepthOffset, shadowWidth);
      lightSpaceView = ls.view;
      lightSpaceProjection = ls.projection;
    }
    float* lsTail = cameraData + kCameraUniformLightSpaceOffsetBytes / sizeof(float);
    std::memcpy(lsTail, lightSpaceView.data(), sizeof(float) * 16);
    std::memcpy(lsTail + 16, lightSpaceProjection.data(), sizeof(float) * 16);
    auto* shadowLs = static_cast<float*>(renderPipeline_->shadowLightSpaceBuffer().mappedData());
    std::memcpy(shadowLs, lightSpaceView.data(), sizeof(float) * 16);
    std::memcpy(shadowLs + 16, lightSpaceProjection.data(), sizeof(float) * 16);
    *reinterpret_cast<FogData*>(cameraData + kCameraUniformFogOffsetBytes / sizeof(float)) = screenshotFog;
    const ClusterLightData clusterLight = buildClusterLightData(lighting.value(), camera.value());
    std::memcpy(cameraData + kCameraUniformClusterOffsetBytes / sizeof(float), &clusterLight, sizeof(clusterLight));
    std::memcpy(cameraData + kCameraUniformSpotOffsetBytes / sizeof(float), &screenshotSpotData,
                sizeof(screenshotSpotData));
    std::memcpy(cameraData + kCameraUniformWindOffsetBytes / sizeof(float), &screenshotWindData,
                sizeof(screenshotWindData));
    std::memcpy(cameraData + kCameraUniformSkyAtmosphereOffsetBytes / sizeof(float), &screenshotSkyData,
                sizeof(screenshotSkyData));

    std::optional<atlantis::renderer::EnvironmentLighting> envView;
    if (environmentLightingResources_.has_value()) envView.emplace(environmentLightingResources_->borrowedView());
    auto offscreen = device_->createOffscreenTarget(
        {.extent = extent, .format = *lastSeenFormat_, .debugName = ATL_DEBUG_NAME("capture_gi_target")});
    auto readback = device_->createBuffer({.purpose = atlantis::rhi::BufferPurpose::Readback,
                                           .sizeBytes = static_cast<std::size_t>(extent.width) * extent.height * 4,
                                           .debugName = ATL_DEBUG_NAME("capture_gi_readback")});
    auto commandList = device_->createCommandList();
    if (offscreen.isErr() || readback.isErr() || commandList.isErr()) {
      return ResultT::Err(connection::ControlError::CaptureFailed);
    }
    auto acquired = offscreen.value()->acquireTarget();
    if (acquired.isErr()) return ResultT::Err(connection::ControlError::CaptureFailed);
    std::unique_ptr<atlantis::rhi::RenderTarget> target = std::move(acquired.value());

    const std::optional<atlantis::renderer::ViewportOverlayDrawList> overlayList =
        overlay.has_value() ? viewportOverlayDrawList(*overlay, *lastSeenFormat_) : std::nullopt;
    const bool drawUi = uiRenderHost_.hasBatches() && uiRenderHost_.prepareForFormat(*device_, *lastSeenFormat_);
    const bool drawHud = hudHost_.hasCommands() && hudHost_.prepareForFormat(*device_, *lastSeenFormat_);
    std::optional<renderer::ProjectedDecalsInput> captureGiDecals;
    std::optional<renderer::WaterSurfacesInput> captureGiWater;
    if ((decalHost_.hasDecals() || waterHost_.hasWaterSurfaces()) && liveView_.depthTexture &&
        liveView_.depthTexture->isSampleable()) {
      const bool hasTransparentDraw = vfxHost_.hasVisibleParticles() || std::ranges::any_of(drawItems, [](const DrawItem& item) {
        return renderer::isTransparentAlphaMode(item.material->alphaMode());
      });
      const bool needLateBlend = !prepared.deferredActive && hasTransparentDraw &&
                                 !(prepared.temporal && prepared.temporal->composition) &&
                                 !(prepared.depthOfField && prepared.depthOfField->continuation);
      if (waterHost_.hasWaterSurfaces()) {
        if (auto w = waterHost_.prepareForFrame(*device_, extent, prepared.beautyCamera.view,
                                                prepared.beautyCamera.projection, prepared.primaryFrustumClip,
                                                needLateBlend, nullptr, {},
                                                lightHost_.surfaceRealism().waterRainIntensity)) {
          captureGiWater.emplace(*w);
        }
      }
      if (decalHost_.hasDecals()) {
        const bool decalBlendCont = needLateBlend && !captureGiWater.has_value();
        if (auto d = decalHost_.prepareForFrame(*device_, extent, prepared.beautyCamera.view,
                                                prepared.beautyCamera.projection, prepared.primaryFrustumClip,
                                                decalBlendCont)) {
          captureGiDecals.emplace(*d);
        }
      }
    }
    std::optional<renderer::VfxRenderInput> captureGiVfx;
    syncAttachedVfxInstances();
    if (vfxHost_.hasVisibleParticles()) {
      const bool sampleableGiDepth = liveView_.depthTexture && liveView_.depthTexture->isSampleable();
      if (auto v = vfxHost_.prepareForFrame(*device_, prepared.unjitteredCamera.worldPosition,
                                            prepared.primaryFrustumClip, extent, sampleableGiDepth, nullptr,
                                            prepared.deferredHasProbeWorldGi)) {
        captureGiVfx.emplace(*v);
      }
    }
    const std::optional<renderer::DeferredTerrainBaseBlendInput> captureGiTerrainBlend =
        (prepared.deferredActive && terrainBlendHost_.hasBaseBlend()) ? terrainBlendHost_.prepareForFrame(*device_)
                                                                      : std::nullopt;
    const std::optional<renderer::DeferredFoliageScatterInput> captureGiFoliage =
        foliageFieldHost_.hasFoliageField()
            ? foliageFieldHost_.prepareForFrame(*device_, prepared.unjitteredCamera.view,
                                                prepared.unjitteredCamera.projection,
                                                prepared.unjitteredCamera.worldPosition)
            : std::nullopt;
    const bool sampleableCaptureGiDepth = liveView_.depthTexture && liveView_.depthTexture->isSampleable();
    const std::optional<renderer::DeferredPbrDecalsInput> captureGiPbrDecals =
        (prepared.deferredActive && sampleableCaptureGiDepth && decalHost_.hasPbrDecals())
            ? decalHost_.prepareDeferredPbrForFrame(*device_, extent, prepared.beautyCamera.view,
                                                    prepared.beautyCamera.projection, prepared.primaryFrustumClip,
                                                    liveView_.hdrColorTarget.get())
            : std::nullopt;
    const auto sceneEnd = renderPipeline_->recordLiveView(
        liveView_, prepared, *commandList.value(), *target,
        renderer::LiveViewRecordBindings{
            .cameraUniformBuffer = *cameraBuffer_,
            .outputTransformPipeline = *outputTransformPipeline,
            .drawItems = drawItems,
            .shadowCasterDrawItems = hasDirectionalLight ? std::span<const DrawItem>(drawItems) : std::span<const DrawItem>(),
            .environmentLighting = envView ? &*envView : nullptr,
            .finalColorState = (overlayList || drawUi || drawHud) ? ResourceState::ColorAttachmentOutput
                                                                  : ResourceState::TransferSource,
            .exposureCompensationEv = activeCamera->camera.exposureCompensationEv,
            .blackSkyBackground = blackSkyBackground_,
            .shadowFrustumClip = hasDirectionalLight
                                     ? std::optional(renderer::cameraViewProjection(lightSpaceView, lightSpaceProjection))
                                     : std::nullopt,
            .directionalCascades = directionalCascades ? &*directionalCascades : nullptr,
            .skinJointPaletteBuffer = skinJointPaletteBuffer,
            .projectedDecals = captureGiDecals ? &*captureGiDecals : nullptr,
            .waterSurfaces = captureGiWater ? &*captureGiWater : nullptr,
            .lodCamera = lodHost_.hasGroups()
                             ? std::optional(lodHost_.makeCameraParams(prepared.unjitteredCamera.worldPosition,
                                                                       prepared.unjitteredCamera.projection))
                             : std::nullopt,
            .vfxParticles = captureGiVfx ? &*captureGiVfx : nullptr,
            .wind = screenshotFrameWind,
            .terrainBaseBlend = captureGiTerrainBlend ? &*captureGiTerrainBlend : nullptr,
            .foliageScatter = captureGiFoliage ? &*captureGiFoliage : nullptr,
            .deferredPbrDecals = captureGiPbrDecals ? &*captureGiPbrDecals : nullptr,
            .useProceduralSky = lightHost_.hasSkyAtmosphere(),
        });
    if (overlayList) {
      static_cast<void>(drawViewportOverlayInto(
          *commandList.value(), *target, sceneEnd,
          (drawUi || drawHud) ? ResourceState::ColorAttachmentOutput : ResourceState::TransferSource,
          camera.value(), *overlayList, liveView_.depthTexture.get()));
    }
    if (drawUi) {
      uiRenderHost_.drawInto(renderPipeline_->renderer(), *device_, *commandList.value(), *target,
                             ResourceState::ColorAttachmentOutput,
                             drawHud ? ResourceState::ColorAttachmentOutput : ResourceState::TransferSource);
    }
    if (drawHud) {
      hudHost_.drawInto(renderPipeline_->renderer(), *device_, *commandList.value(), *target,
                        ResourceState::ColorAttachmentOutput, ResourceState::TransferSource);
    }

    atlantis::render_graph::RenderGraphBuilder copyBuilder;
    const auto copyRes = copyBuilder.declareResource("capture-gi-color");
    const auto copyPass = copyBuilder.declarePass("capture-gi-copy");
    copyBuilder.writes(copyPass, copyRes, ResourceState::TransferSource);
    atlantis::rhi::Buffer& rb = *readback.value();
    copyBuilder.setExecute(copyPass, [&target, &rb](atlantis::rhi::CommandList& cmd) {
      cmd.copyRenderTargetToBuffer(*target, rb);
    });
    auto compiled = copyBuilder.compile();
    if (compiled.isErr()) return ResultT::Err(connection::ControlError::CaptureFailed);
    atlantis::render_graph::execute(compiled.value(),
                                    {{.resource = compiled.value().resourceAt(0),
                                      .target = target.get(),
                                      .incomingState = ResourceState::TransferSource,
                                      .finalState = std::nullopt}},
                                    *commandList.value());
    auto submitted = device_->submit(std::move(commandList.value()), *target);
    const bool ok = submitted.isOk() && device_->waitIdle().isOk();
    renderPipeline_->commitLiveView(liveView_, prepared, ok);
    target.reset();
    if (!ok) return ResultT::Err(connection::ControlError::CaptureFailed);

    const auto* pixels = static_cast<const std::uint8_t*>(rb.mappedData());
    const bool bgra = *lastSeenFormat_ == atlantis::rhi::Format::Bgra8Unorm ||
                      *lastSeenFormat_ == atlantis::rhi::Format::Bgra8Srgb;
    if (!detail::writePng(path, extent.width, extent.height,
                          std::span<const std::uint8_t>(pixels, static_cast<std::size_t>(extent.width) * extent.height * 4),
                          bgra)) {
      return ResultT::Err(connection::ControlError::CaptureFailed);
    }
    return ResultT::Ok(connection::CapturedImage{path, extent.width, extent.height});
  }
#ifdef ATLANTIS_DEFERRED_FRAME
  if (renderPathRequest_ == RenderPath::Deferred) {
    if (device_->waitIdle().isErr()) {
      lifecycle_.markFailed();
      return ResultT::Err(connection::ControlError::CaptureFailed);
    }
    const bool hasSkinnedAnimators = animationHost_.hasSkinnedAnimators();
    if (animationHost_.prepareGpuPalette(*device_) == nullptr && hasSkinnedAnimators) {
      return ResultT::Err(connection::ControlError::CaptureFailed);
    }
    detail::CaptureVariant variant;
    variant.camera = *activeCamera;
    variant.lighting = lighting.value();
    variant.shadowDepthOffset = shadowDepthOffset;
    variant.shadowWidth = shadowWidth;
    variant.shadowCascadeDistance = shadowCascadeDistance;
    variant.fogOverride = screenshotFog;
    variant.spotData = screenshotSpotData;
    variant.windData = screenshotWindData;
    variant.wind = screenshotFrameWind;
    variant.items = assembleCaptureDrawItems(collectActiveSceneRenderables());
    const auto overlayList = overlay ? viewportOverlayDrawList(*overlay, *lastSeenFormat_) : std::nullopt;
    std::vector<std::uint8_t> png;
    const BootstrapConfig config;
    if (captureNormalFrames(extent, camera.value(), std::span(&variant, 1), std::span(&png, 1), config, {}, true,
                            overlayList ? &*overlayList : nullptr))
      return ResultT::Err(connection::ControlError::CaptureFailed);
    const std::filesystem::path targetPath(std::u8string(path.begin(), path.end()));
    std::error_code ec;
    const auto nonce = std::chrono::steady_clock::now().time_since_epoch().count();
    std::filesystem::path tmpPath = targetPath;
    tmpPath += ".tmp." + std::to_string(nonce);
    {
      std::ofstream stream(tmpPath, std::ios::binary | std::ios::trunc);
      stream.write(reinterpret_cast<const char*>(png.data()), static_cast<std::streamsize>(png.size()));
      stream.flush();
      if (!stream) {
        stream.close();
        std::filesystem::remove(tmpPath, ec);
        return ResultT::Err(connection::ControlError::CaptureFailed);
      }
    }
    std::filesystem::rename(tmpPath, targetPath, ec);
    if (ec) {
      std::error_code rmEc;
      std::filesystem::remove(tmpPath, rmEc);
      return ResultT::Err(connection::ControlError::CaptureFailed);
    }
    return ResultT::Ok(connection::CapturedImage{path, extent.width, extent.height});
  }
#endif

  if (device_->waitIdle().isErr()) {
    lifecycle_.markFailed();
    return ResultT::Err(connection::ControlError::CaptureFailed);
  }
  const bool hasSkinnedAnimators = animationHost_.hasSkinnedAnimators();
  atlantis::rhi::Buffer* skinJointPaletteBuffer = animationHost_.prepareGpuPalette(*device_);
  if (skinJointPaletteBuffer == nullptr && hasSkinnedAnimators) {
    return ResultT::Err(connection::ControlError::CaptureFailed);
  }
  auto drawItems = assembleCaptureDrawItems(collectActiveSceneRenderables());
  std::unique_ptr<rhi::ShadowMap> localShadowAtlas;
  std::optional<renderer::LocalShadowInput> localShadow;
  if (const auto localLight = toRendererLocalShadowLight(lighting.value())) {
    localShadowAtlas = renderPipeline_->createLocalShadowAtlas("point-shadow-capture-atlas");
    if (localShadowAtlas && renderPipeline_->prepareLocalShadowPipelines(liveView_, drawItems, *localLight)) {
      if (const auto input = renderPipeline_->localShadowInput(*localLight, localShadowAtlas.get(), drawItems))
        localShadow.emplace(*input);
    } else {
      lighting.value().localShadowPointSlot = 0;
      renderPipeline_->logLocalShadowFallback(liveView_, sceneGeneration_);
    }
  }
  std::unique_ptr<rhi::ShadowMap> cascadeShadowAtlas;
  std::uint32_t cascadeTileSize = 0;
  renderer::MaskShadowCasterCache captureMaskCasters;
  std::vector<rhi::Pipeline*> captureMaskPipelines;
  std::optional<renderer::DirectionalShadowCascadeInput> directionalCascades;
  DirectionalShadowCascadeData cascadeData{};
  const bool hasDirectionalLight = lighting.value().directionalLightCount > 0;
  if (hasDirectionalLight && shadowCascadeDistance > 0.0f) {
    auto [atlas, tileSize] = renderPipeline_->createDirectionalCascadeAtlas("directional-cascade-screenshot-atlas");
    cascadeShadowAtlas = std::move(atlas);
    cascadeTileSize = tileSize;
    if (cascadeShadowAtlas && cascadeTileSize > 0 &&
        renderPipeline_->prepareDirectionalCascadePipelines(captureMaskCasters, drawItems, captureMaskPipelines)) {
      const auto& gpuDirection = lighting.value().directionalLights[0].direction;
      cascadeData = computeDirectionalShadowCascades(
          camera.value(), Vec3{gpuDirection[0], gpuDirection[1], gpuDirection[2]}, shadowCascadeDistance,
          cascadeTileSize);
      if (lightHost_.surfaceRealism().shadowSoftnessTan > 0.0f) {
        cascadeData.params[2] = lightHost_.surfaceRealism().shadowSoftnessTan;
        cascadeData.params[3] = lightHost_.surfaceRealism().shadowMaxPenumbraTexels;
      }
      lighting.value().directionalShadowCascadeCount = kDirectionalShadowCascadeCount;
      directionalCascades.emplace(renderer::DirectionalShadowCascadeInput{
          .atlas = *cascadeShadowAtlas,
          .opaquePipeline = *renderPipeline_->localShadowCaster(),
          .cascadeViewProjections = {cascadeData.viewProjection[0], cascadeData.viewProjection[1],
                                     cascadeData.viewProjection[2], cascadeData.viewProjection[3]},
          .tileSize = cascadeTileSize,
          .maskPipelinesByDrawItem = captureMaskPipelines,
      });
    } else {
      lighting.value().directionalShadowCascadeCount = 0;
    }
  }
  auto* cameraData = static_cast<float*>(cameraBuffer_->mappedData());
  for (std::size_t i = 0; i < 16; ++i) cameraData[i] = camera.value().view[i];
  for (std::size_t i = 0; i < 16; ++i) cameraData[16 + i] = camera.value().projection[i];
  *reinterpret_cast<FrameLightingData*>(cameraData + 32) = lighting.value();
  auto* cameraWorldPositionData =
      reinterpret_cast<CameraWorldPositionData*>(cameraData + kCameraUniformWorldPositionOffsetBytes / sizeof(float));
  *cameraWorldPositionData = extractCameraWorldPosition(activeCamera->worldMatrix);
  const std::array<float, 3> cameraWorldPosition{cameraWorldPositionData->x, cameraWorldPositionData->y,
                                                 cameraWorldPositionData->z};
  const auto activeCam = toRendererCameraState(camera.value(), activeCamera->worldMatrix, *cameraWorldPositionData);
  SkyAtmosphereData forwardSkyData = toGpuSkyAtmosphereData(lightHost_.skyAtmosphere());
  forwardSkyData.cloudParams1[3] = lightHost_.surfaceRealism().foliageTranslucency;
  if (lightHost_.skyAtmosphere().enabled && lightHost_.skyAtmosphere().driveAmbientSh) {
    writeEnvironmentIrradianceSh(
        std::span<float, 36>(cameraData + kCameraUniformIrradianceShOffsetBytes / sizeof(float), 36),
        &lightHost_.resolveProceduralSkyIrradianceSh(lighting.value()));
  }
  std::memcpy(cameraData + kCameraUniformShadowCascadeOffsetBytes / sizeof(float), &cascadeData, sizeof(cascadeData));
  Mat4 lightSpaceView = identityMatrix();
  Mat4 lightSpaceProjection = identityMatrix();
  if (hasDirectionalLight) {
    const auto& gpuDirection = lighting.value().directionalLights[0].direction;
    const CameraMatrices lightSpace =
        computeShadowLightSpaceMatrices(Vec3{gpuDirection[0], gpuDirection[1], gpuDirection[2]}, shadowDepthOffset, shadowWidth);
    lightSpaceView = lightSpace.view;
    lightSpaceProjection = lightSpace.projection;
  }
  float* lightSpaceTail = cameraData + kCameraUniformLightSpaceOffsetBytes / sizeof(float);
  std::memcpy(lightSpaceTail, lightSpaceView.data(), sizeof(float) * 16);
  std::memcpy(lightSpaceTail + 16, lightSpaceProjection.data(), sizeof(float) * 16);
  auto* shadowLightSpaceData = static_cast<float*>(renderPipeline_->shadowLightSpaceBuffer().mappedData());
  std::memcpy(shadowLightSpaceData, lightSpaceView.data(), sizeof(float) * 16);
  std::memcpy(shadowLightSpaceData + 16, lightSpaceProjection.data(), sizeof(float) * 16);
  *reinterpret_cast<FogData*>(cameraData + kCameraUniformFogOffsetBytes / sizeof(float)) = screenshotFog;
  // Plan 0061 Stage 2: the cluster region, as runFrame() writes it.
  const ClusterLightData clusterLightData =
      buildClusterLightData(lighting.value(), camera.value());
  std::memcpy(cameraData + kCameraUniformClusterOffsetBytes / sizeof(float), &clusterLightData, sizeof(clusterLightData));
  std::memcpy(cameraData + kCameraUniformSpotOffsetBytes / sizeof(float), &screenshotSpotData,
              sizeof(screenshotSpotData));
  std::memcpy(cameraData + kCameraUniformWindOffsetBytes / sizeof(float), &screenshotWindData,
              sizeof(screenshotWindData));
  std::memcpy(cameraData + kCameraUniformSkyAtmosphereOffsetBytes / sizeof(float), &forwardSkyData,
              sizeof(forwardSkyData));

  renderer::PlanarResources planarScratch;
  std::optional<renderer::PlanarReflectionInput> planar;
  if (planarReceiver_) {
    const auto view = renderPipeline_->preparePlanarReflection(
        planarScratch, toRendererPlanarSurface(planarReceiver_->surface), drawItems, activeCam, extent, false, true);
    if (view) planar.emplace(writePlanarReflection(planarScratch, *view, *cameraBuffer_));
  }

  std::optional<atlantis::renderer::EnvironmentLighting> environmentLightingView;
  if (environmentLightingResources_.has_value()) {
    environmentLightingView.emplace(environmentLightingResources_->borrowedView());
  }
  std::optional<atlantis::renderer::BloomInput> bloomInput;
  const auto& liveBloomPipelines = renderPipeline_->bloomPipelines();
  if (activeCamera->camera.bloom.strength > 0.0f && liveView_.bloomTargets.has_value() && liveBloomPipelines[0]) {
    bloomInput.emplace(atlantis::renderer::BloomInput{.targets = *liveView_.bloomTargets,
                                                      .strength = activeCamera->camera.bloom.strength,
                                                      .threshold = activeCamera->camera.bloom.threshold});
    for (std::size_t i = 0; i < liveBloomPipelines.size(); ++i) bloomInput->pipelines[i] = liveBloomPipelines[i].get();
  }

  auto offscreen = device_->createOffscreenTarget(
      {.extent = extent, .format = *lastSeenFormat_, .debugName = ATL_DEBUG_NAME("capture_target")});
  auto readback = device_->createBuffer({.purpose = atlantis::rhi::BufferPurpose::Readback,
                                         .sizeBytes = static_cast<std::size_t>(extent.width) * extent.height * 4,
                                         .debugName = ATL_DEBUG_NAME("capture_readback")});
  auto commandList = device_->createCommandList();
  if (offscreen.isErr() || readback.isErr() || commandList.isErr()) {
    return ResultT::Err(connection::ControlError::CaptureFailed);
  }
  auto acquired = offscreen.value()->acquireTarget();
  if (acquired.isErr()) return ResultT::Err(connection::ControlError::CaptureFailed);
  std::unique_ptr<atlantis::rhi::RenderTarget> target = std::move(acquired.value());

  // Plan 0066 P4 (Spec 0066 R5; ADR-0132 D2): the requester's own overlay,
  // when its step asked -- never the window's union -- drawn as runFrame()
  // draws one; without it, the capture is exactly as before.
  const std::optional<atlantis::renderer::ViewportOverlayDrawList> overlayList =
      overlay.has_value() ? viewportOverlayDrawList(*overlay, *lastSeenFormat_) : std::nullopt;
  const bool drawUi = uiRenderHost_.hasBatches() && uiRenderHost_.prepareForFormat(*device_, *lastSeenFormat_);
  const bool drawHud = hudHost_.hasCommands() && hudHost_.prepareForFormat(*device_, *lastSeenFormat_);
  captureAmbientOcclusion_.retire();
  renderer::AmbientOcclusionDraws aoDraws;
  const auto ao = activeCamera->camera.ambientOcclusion
      ? renderPipeline_->prepareAmbientOcclusion(captureAmbientOcclusion_, aoDraws, drawItems, activeCam, extent,
                                                 localShadow.has_value(), false, nullptr,
                                                 activeEffects.ambientOcclusionParams)
      : std::nullopt;
  renderer::TemporalResources captureTemporal;
  std::unique_ptr<rhi::Texture> captureTemporalDepth;
  std::optional<renderer::TemporalAntialiasingInput> temporal;
  if (activeCamera->camera.temporalAntialiasing && renderPipeline_->prepareTemporalResources(
      captureTemporal, captureTemporalDepth, extent,
      vfxHost_.hasVisibleParticles() || std::ranges::any_of(drawItems, [](const auto& item) {
        return renderer::isTransparentAlphaMode(item.material->alphaMode());
      }))) {
    temporal.emplace(renderPipeline_->temporalInput(
          captureTemporal, activeCam, std::exp2(activeEffects.exposureCompensationEv)));
  }
  renderer::DiffuseGiResources captureGi;
  std::vector<rhi::Pipeline*> captureGiDraws;
  const auto gi = activeCamera->camera.screenSpaceDiffuseGi
      ? renderPipeline_->prepareDiffuseGi(captureGi, captureGiDraws, captureTemporalDepth, drawItems, activeCam, extent,
                                          ao ? &*ao : nullptr, localShadow.has_value(), temporal.has_value(), false,
                                          nullptr, vfxHost_.hasVisibleParticles())
      : std::nullopt;
  const auto lookLut = prepareLookLutOutput(*lastSeenFormat_, activeCamera->camera);
  renderer::DepthOfFieldResources captureDof;
  const auto dof = activeCamera->camera.depthOfField.active()
      ? renderPipeline_->prepareDepthOfField(captureDof, captureTemporalDepth, extent, activeEffects.depthOfField,
                                             activeCam, drawItems, temporal && temporal->composition, false, nullptr,
                                             vfxHost_.hasVisibleParticles())
      : std::nullopt;
  if ((decalHost_.hasDecals() || waterHost_.hasWaterSurfaces() || vfxHost_.needsSampleableDepth() ||
       lightHost_.hasVolumetricFog()) &&
      !captureTemporalDepth &&
      (!liveView_.depthTexture || !liveView_.depthTexture->isSampleable())) {
    if (auto sampled = device_->createTexture(
            {.extent = extent, .sampled = true, .debugName = ATL_DEBUG_NAME("capture_decal_depth")});
        sampled.isOk()) {
      captureTemporalDepth = std::move(sampled.value());
    }
  }
  auto& captureDepth = (temporal || gi || dof || captureTemporalDepth) ? *captureTemporalDepth : *liveView_.depthTexture;
  const auto captureClip = renderer::cameraViewProjection(camera.value().view, camera.value().projection);
  const auto primaryClip =
      temporal ? renderer::temporalFrustumClip(captureClip, static_cast<float>(extent.width),
                                               static_cast<float>(extent.height))
               : captureClip;
  std::optional<renderer::ProjectedDecalsInput> captureForwardDecals;
  std::optional<renderer::WaterSurfacesInput> captureForwardWater;
  if ((decalHost_.hasDecals() || waterHost_.hasWaterSurfaces()) && captureDepth.isSampleable()) {
    const bool hasTransparentDraw = vfxHost_.hasVisibleParticles() || std::ranges::any_of(drawItems, [](const DrawItem& item) {
      return renderer::isTransparentAlphaMode(item.material->alphaMode());
    });
    const bool needLateBlend =
        hasTransparentDraw && !(temporal && temporal->composition) && !(dof && dof->continuation);
    if (waterHost_.hasWaterSurfaces()) {
      if (auto w = waterHost_.prepareForFrame(*device_, extent, camera.value().view, camera.value().projection,
                                              primaryClip, needLateBlend, nullptr, {},
                                              lightHost_.surfaceRealism().waterRainIntensity)) {
        captureForwardWater.emplace(*w);
      }
    }
    if (decalHost_.hasDecals()) {
      const bool decalBlendCont = needLateBlend && !captureForwardWater.has_value();
      if (auto d = decalHost_.prepareForFrame(*device_, extent, camera.value().view, camera.value().projection,
                                              primaryClip, decalBlendCont)) {
        captureForwardDecals.emplace(*d);
      }
    }
  }
  syncAttachedVfxInstances();
  std::optional<renderer::VfxRenderInput> captureForwardVfx;
  if (vfxHost_.hasVisibleParticles()) {
    if (auto v = vfxHost_.prepareForFrame(*device_, cameraWorldPosition, primaryClip, extent,
                                          captureDepth.isSampleable())) {
      captureForwardVfx.emplace(*v);
    }
  }
  const ColorGradingSettings& cgShot = lightHost_.colorGrading();
  const renderer::ViewColorGradingSettings viewCgShot{
      .toneMapOperator = static_cast<renderer::ToneMapOperator>(cgShot.toneMapOperator),
      .exposureBiasEv = cgShot.exposureBiasEv,
      .contrast = cgShot.contrast,
      .saturation = cgShot.saturation,
      .temperature = cgShot.temperature,
      .tint = cgShot.tint,
      .agxPunchy = cgShot.agxPunchy,
      .liftRgb = cgShot.liftRgb,
      .gammaRgb = cgShot.gammaRgb,
      .gainRgb = cgShot.gainRgb,
  };
  const auto captureFilmicOutput =
      viewCgShot.active()
          ? renderPipeline_->prepareFilmicOutput(*lastSeenFormat_, viewCgShot, shadowGrade.has_value(),
                                                 lookLut.has_value(), activeLensOn)
          : std::nullopt;
  if (activeLensOn && !captureFilmicOutput) {
    if (auto* lensPipe = renderPipeline_->prepareLensOutputPipeline(*lastSeenFormat_)) {
      outputTransformPipeline = lensPipe;
    }
  }
  std::optional<renderer::SkinningInput> captureSkinning;
  std::optional<renderer::InstancingInput> captureInstancing;
  if (skinJointPaletteBuffer != nullptr || (screenshotFrameWind.has_value() && directionalCascades.has_value())) {
    renderer::PreparedLiveView capturePrepared{};
    if (localShadow) capturePrepared.localShadow.emplace(*localShadow);
    if (ao) capturePrepared.ambientOcclusion.emplace(*ao);
    if (gi) capturePrepared.diffuseGi.emplace(*gi);
    const renderer::LiveViewRecordBindings captureBindings{
        .cameraUniformBuffer = *cameraBuffer_,
        .outputTransformPipeline = *outputTransformPipeline,
        .drawItems = drawItems,
        .shadowCasterDrawItems = hasDirectionalLight ? std::span<const DrawItem>(drawItems) : std::span<const DrawItem>(),
        .planar = planar ? &*planar : nullptr,
        .directionalCascades = directionalCascades ? &*directionalCascades : nullptr,
        .skinJointPaletteBuffer = skinJointPaletteBuffer,
        .wind = screenshotFrameWind,
    };
    if (skinJointPaletteBuffer != nullptr) {
      captureSkinning = renderPipeline_->prepareSkinning(liveView_, capturePrepared, captureBindings);
    }
    if (screenshotFrameWind.has_value() && directionalCascades.has_value()) {
      captureInstancing = renderPipeline_->prepareInstancing(liveView_, capturePrepared, captureBindings);
    }
  }
  const std::optional<renderer::DeferredFoliageScatterInput> captureForwardFoliage =
      foliageFieldHost_.hasFoliageField()
          ? foliageFieldHost_.prepareForFrame(*device_, camera.value().view, camera.value().projection,
                                              cameraWorldPosition)
          : std::nullopt;
  renderer::VolumetricFogResources captureForwardVolFogResources;
  std::optional<renderer::VolumetricFogRenderInput> captureForwardVolFog;
  if (lightHost_.hasVolumetricFog() && captureDepth.isSampleable()) {
    const renderer::ViewCameraState volCam{
        camera.value().view, camera.value().projection, activeCamera->worldMatrix, cameraWorldPosition};
    if (auto vf = renderPipeline_->prepareCaptureVolumetricFog(
            captureForwardVolFogResources, extent, toRendererVolumetricFog(lightHost_.volumetricFog()), volCam,
            hasDirectionalLight, localShadow.has_value(), /*hasWorldProbe=*/false, blackSkyBackground_)) {
      captureForwardVolFog.emplace(*vf);
    }
  }
  const atlantis::renderer::FrameEndStates sceneEnd = renderPipeline_->renderer().drawFrame(
      *commandList.value(), renderer::FrameRenderParams{
      .colorTarget = *target,
      .depthTarget = captureDepth,
      .cameraUniformBuffer = *cameraBuffer_,
      .drawItems = drawItems,
      .finalColorState = (overlayList || drawUi || drawHud) ? ResourceState::ColorAttachmentOutput : ResourceState::TransferSource,
      .hdrColorTarget = *liveView_.hdrColorTarget,
      .fullscreenTriangleVertexBuffer = renderPipeline_->fullscreenTriangleVertexBuffer(),
      .fullscreenTriangleIndexBuffer = renderPipeline_->fullscreenTriangleIndexBuffer(),
      .outputTransformPipeline = *outputTransformPipeline,
      .outputTransformSampler = renderPipeline_->outputTransformSampler(),
      .outputTransformExposureCompensationEv = activeCamera->camera.exposureCompensationEv,
      .environmentLighting = environmentLightingView.has_value() ? &*environmentLightingView : nullptr,
      .skyPipeline = renderPipeline_->skyPipeline(),
      .shadowMap = renderPipeline_->shadowMap(),
      .shadowMapSampler = renderPipeline_->shadowMapSampler(),
      .shadowCastPipeline = renderPipeline_->shadowCastPipeline(),
      .shadowLightSpaceBuffer = renderPipeline_->shadowLightSpaceBuffer(),
      .shadowCasterDrawItems = hasDirectionalLight ? std::span<const DrawItem>(drawItems) : std::span<const DrawItem>(),
      .cameraWorldPosition = cameraWorldPosition,
      .bloom = bloomInput.has_value() ? &*bloomInput : nullptr,
      .localShadow = localShadow ? &*localShadow : nullptr,
      .planar = planar ? &*planar : nullptr,
      .shadowGrade = shadowGrade ? &*shadowGrade : nullptr,
      .ambientOcclusion = ao ? &*ao : nullptr,
      .temporal = temporal ? &*temporal : nullptr,
      .diffuseGi = gi ? &*gi : nullptr,
      .lookLut = lookLut ? &*lookLut : nullptr,
      .depthOfField = dof ? &*dof : nullptr,
      .lens = activeLens ? &*activeLens : nullptr,
      .blackSkyBackground = blackSkyBackground_,
      .primaryFrustumClip = primaryClip,
      .shadowFrustumClip = hasDirectionalLight
                               ? std::optional(renderer::cameraViewProjection(lightSpaceView, lightSpaceProjection))
                               : std::nullopt,
      .directionalCascades = directionalCascades ? &*directionalCascades : nullptr,
      .instancing = captureInstancing ? &*captureInstancing : nullptr,
      .skinning = captureSkinning ? &*captureSkinning : nullptr,
      .projectedDecals = captureForwardDecals ? &*captureForwardDecals : nullptr,
      .waterSurfaces = captureForwardWater ? &*captureForwardWater : nullptr,
      .lodCamera = lodHost_.hasGroups()
                       ? std::optional(lodHost_.makeCameraParams(cameraWorldPosition, camera.value().projection))
                       : std::nullopt,
      .vfxParticles = captureForwardVfx ? &*captureForwardVfx : nullptr,
      .wind = screenshotFrameWind,
      .foliageScatter = captureForwardFoliage ? &*captureForwardFoliage : nullptr,
      .filmicOutput = captureFilmicOutput ? &*captureFilmicOutput : nullptr,
      .volumetricFog = captureForwardVolFog ? &*captureForwardVolFog : nullptr,
      .proceduralSkyPipeline = lightHost_.hasSkyAtmosphere() ? renderPipeline_->ensureProceduralSkyPipeline()
                                                             : nullptr,
  });
  if (overlayList) {
    static_cast<void>(drawViewportOverlayInto(*commandList.value(), *target, sceneEnd,
                                              (drawUi || drawHud) ? ResourceState::ColorAttachmentOutput : ResourceState::TransferSource,
                                              camera.value(), *overlayList, &captureDepth));
  }
  if (drawUi) {
    uiRenderHost_.drawInto(renderPipeline_->renderer(), *device_, *commandList.value(), *target,
                           ResourceState::ColorAttachmentOutput,
                           drawHud ? ResourceState::ColorAttachmentOutput : ResourceState::TransferSource);
  }
  if (drawHud) {
    hudHost_.drawInto(renderPipeline_->renderer(), *device_, *commandList.value(), *target,
                      ResourceState::ColorAttachmentOutput, ResourceState::TransferSource);
  }

  // The readback copy, as a RenderGraph pass (the image-regression fixtures'
  // shape): the target is already in TransferSource.
  atlantis::render_graph::RenderGraphBuilder copyBuilder;
  const auto copyResource = copyBuilder.declareResource("capture-color");
  const auto copyPass = copyBuilder.declarePass("capture-copy-to-buffer");
  copyBuilder.writes(copyPass, copyResource, ResourceState::TransferSource);
  atlantis::rhi::Buffer& readbackBuffer = *readback.value();
  copyBuilder.setExecute(copyPass, [&target, &readbackBuffer](atlantis::rhi::CommandList& cmd) {
    cmd.copyRenderTargetToBuffer(*target, readbackBuffer);
  });
  auto compiled = copyBuilder.compile();
  if (compiled.isErr()) return ResultT::Err(connection::ControlError::CaptureFailed);
  const std::vector<atlantis::render_graph::ResourceBinding> bindings{
      {.resource = compiled.value().resourceAt(0),
       .target = target.get(),
       .incomingState = ResourceState::TransferSource,
       .finalState = std::nullopt}};
  atlantis::render_graph::execute(compiled.value(), bindings, *commandList.value());

  auto submitted = device_->submit(std::move(commandList.value()), *target);
  if (submitted.isErr() || device_->waitIdle().isErr()) return ResultT::Err(connection::ControlError::CaptureFailed);
  captureAmbientOcclusion_.retire();
  target.reset();  // ends the borrow (ADR-0038)

  const auto* pixels = static_cast<const std::uint8_t*>(readbackBuffer.mappedData());
  const bool bgra =
      *lastSeenFormat_ == atlantis::rhi::Format::Bgra8Unorm || *lastSeenFormat_ == atlantis::rhi::Format::Bgra8Srgb;
  if (!detail::writePng(path, extent.width, extent.height,
                        std::span<const std::uint8_t>(pixels, static_cast<std::size_t>(extent.width) * extent.height * 4),
                        bgra)) {
    return ResultT::Err(connection::ControlError::CaptureFailed);
  }
  return ResultT::Ok(connection::CapturedImage{path, extent.width, extent.height});
}

}  // namespace atlantis::runtime
