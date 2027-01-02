#include "capture_scene.h"

#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/types.h>
#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/shader_system/shader_manifest.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>

#include <algorithm>
#include <array>
#include <bit>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <memory>
#include <set>
#include <span>
#include <vector>

#include "catalog_scene.h"
#include "diffuse_gi_voxelizer.h"
#include "triangle_bvh.h"
#include "triangle_reference.h"

namespace atlantis::gi_reference {

namespace {

using namespace atlantis::rhi;
using namespace atlantis::renderer;
using namespace atlantis::render_graph;
using atlantis::runtime::CameraMatrices;
using atlantis::runtime::CameraWorldPositionData;
using atlantis::runtime::ClusterLightData;
using atlantis::runtime::FogData;
using atlantis::runtime::FrameLightingData;
using atlantis::runtime::allLightsClusterLightData;
using atlantis::runtime::computeShadowLightSpaceMatrices;
using atlantis::runtime::detail::VoxelMeshInstance;
using atlantis::runtime::detail::voxelizeStaticScene;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::uint32_t kAreaLightFlagAffectDirect = 2U;
constexpr std::uint32_t kAreaLightFlagAffectGi = 4U;
constexpr std::uint32_t kAreaLightFlagTwoSided = 1U;

static_assert(sizeof(ReferenceVertex60) == atlantis::asset_system::kMeshArtifactVertexStrideBytes);

bool readSpirvFile(const std::filesystem::path& path, std::vector<std::uint32_t>& outWords, std::string& outError) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in.is_open()) {
    outError = "Failed to open SPIR-V: " + path.string();
    return false;
  }
  const auto bytes = in.tellg();
  if (bytes <= 0 || (bytes % 4) != 0) {
    outError = "Invalid SPIR-V byte length: " + path.string();
    return false;
  }
  in.seekg(0);
  outWords.resize(static_cast<std::size_t>(bytes) / 4U);
  if (!in.read(reinterpret_cast<char*>(outWords.data()), bytes).good()) {
    outError = "Failed to read SPIR-V: " + path.string();
    return false;
  }
  return true;
}

VertexInputLayout pbrLayout60() {
  using namespace atlantis::asset_system;
  return {sizeof(ReferenceVertex60),
          {{0, kMeshArtifactPositionOffsetBytes, VertexAttributeFormat::Float3},
           {1, kMeshArtifactUv0OffsetBytes, VertexAttributeFormat::Float2},
           {2, kMeshArtifactNormalOffsetBytes, VertexAttributeFormat::Float3}}};
}

bool buildShaderSet(const ShaderManifest& manifest, RenderPipelineShaderSet& outSet, std::string& outError) {
  RenderPipelineShaderSet s{};
  for (const auto& e : manifest.entries) {
    s.artifacts[e.id] = {manifest.rootDirectory / e.vertexSpirv, manifest.rootDirectory / e.fragmentSpirv};
  }
  for (const auto& c : manifest.computeEntries) {
    s.computeArtifacts[c.id] = manifest.rootDirectory / c.computeSpirv;
  }
  auto loadPair = [&](const char* id, const VertexInputLayout& layout, ShaderPairBlob& dst) -> bool {
    const auto vp = manifest.resolveVertexSpirv(id);
    const auto fp = manifest.resolveFragmentSpirv(id);
    if (!vp.has_value() || !fp.has_value()) {
      outError = std::string("Missing shader manifest entry: ") + id;
      return false;
    }
    dst.layout = layout;
    return readSpirvFile(*vp, dst.vertexSpirv, outError) && readSpirvFile(*fp, dst.fragmentSpirv, outError);
  };
  const VertexInputLayout posOnly{sizeof(ReferenceVertex60), {{0, 0, VertexAttributeFormat::Float3}}};
  const VertexInputLayout fsLayout{sizeof(float) * 2, {{0, 0, VertexAttributeFormat::Float2}}};
  if (!loadPair("pbr_direct_lit", pbrLayout60(), s.pbrDirectLit)) return false;
  if (!loadPair("shadow_cast", posOnly, s.shadowCast)) return false;
  if (!loadPair("output_transform_unorm", fsLayout, s.outputTransformUnorm)) return false;
  if (!loadPair("output_transform_srgb", fsLayout, s.outputTransformSrgb)) return false;
  s.cameraUniformBufferBytes = atlantis::runtime::kCameraUniformBufferSizeBytes;
  outSet = std::move(s);
  return true;
}

bool uploadSolid2d(Device& device, std::array<std::uint8_t, 4> px, std::unique_ptr<SampledTexture>& outTex,
                   std::string& outError) {
  auto tex = device.createSampledTexture(
      {.extent = {1, 1}, .format = SampledTextureFormat::Rgba8Srgb, .mipLevelCount = 1});
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = 4U});
  auto cmd = device.createCommandList();
  if (tex.isErr() || staging.isErr() || cmd.isErr()) {
    outError = "Failed to allocate 1x1 solid texture resources";
    return false;
  }
  std::memcpy(staging.value()->mappedData(), px.data(), 4U);
  RenderGraphBuilder g;
  const auto r = g.declareResource("solid_2d");
  const auto p = g.declarePass("upload_2d");
  g.writes(p, r, ResourceState::TransferDestination);
  g.setExecute(p, [&](CommandList& c) { c.copyBufferToTexture(*staging.value(), *tex.value()); });
  const auto compiled = g.compile();
  if (compiled.isErr()) {
    outError = "Failed to compile solid texture upload graph";
    return false;
  }
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .sampledTexture = tex.value().get(),
            .finalState = ResourceState::ShaderRead}},
          *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) {
    outError = "Failed to submit solid texture upload";
    return false;
  }
  outTex = std::move(tex.value());
  return true;
}

void writeCameraUniform(Buffer& cameraBuf, Buffer* shadowLightBuf, const TriangleCamera& cam,
                        const FrameLightingData& lighting, float shadowDepthOffset, float shadowWidth) noexcept {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  const CameraMatrices camMats{cam.viewMatrix, cam.projectionMatrix};
  std::memcpy(dst + 0, &camMats, sizeof(camMats));
  std::memcpy(dst + atlantis::runtime::kCameraUniformLightingOffsetBytes, &lighting, sizeof(lighting));

  const CameraWorldPositionData eyePos{static_cast<float>(cam.eye.x), static_cast<float>(cam.eye.y),
                                       static_cast<float>(cam.eye.z), 0.0f};
  std::memcpy(dst + atlantis::runtime::kCameraUniformWorldPositionOffsetBytes, &eyePos, sizeof(eyePos));

  const std::array<float, 16> id{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::array<float, 16> lightView = id;
  std::array<float, 16> lightProj = id;
  if (lighting.directionalLightCount > 0U) {
    const auto& d = lighting.directionalLights[0].direction;
    const CameraMatrices ls =
        computeShadowLightSpaceMatrices(atlantis::runtime::Vec3{d[0], d[1], d[2]}, shadowDepthOffset, shadowWidth);
    lightView = ls.view;
    lightProj = ls.projection;
  }
  std::memcpy(dst + atlantis::runtime::kCameraUniformLightSpaceOffsetBytes, lightView.data(), 64);
  std::memcpy(dst + atlantis::runtime::kCameraUniformLightSpaceOffsetBytes + 64, lightProj.data(), 64);
  if (shadowLightBuf != nullptr && shadowLightBuf->mappedData() != nullptr && shadowLightBuf->sizeBytes() >= 128) {
    auto* sDst = static_cast<std::uint8_t*>(shadowLightBuf->mappedData());
    std::memcpy(sDst + 0, lightView.data(), 64);
    std::memcpy(sDst + 64, lightProj.data(), 64);
  }

  const FogData fog{};
  std::memcpy(dst + atlantis::runtime::kCameraUniformFogOffsetBytes, &fog, sizeof(fog));

  const ClusterLightData clusters = allLightsClusterLightData(lighting, camMats);
  std::memcpy(dst + atlantis::runtime::kCameraUniformClusterOffsetBytes, &clusters, sizeof(clusters));
}

bool readbackLinearHdr(Device& device, ComputePipeline& readbackPipe, HdrColorTarget& hdr, Sampler& sampler,
                       Extent2D extent, std::vector<std::array<float, 4>>& outRgba, std::string& outError) {
  const std::size_t count = static_cast<std::size_t>(extent.width) * static_cast<std::size_t>(extent.height);
  const std::size_t bytes = count * 4U * sizeof(float);
  auto gpuOut = device.createBuffer(
      {.purpose = BufferPurpose::StorageReadWrite, .sizeBytes = bytes, .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto readback = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  auto cmd = device.createCommandList();
  if (gpuOut.isErr() || readback.isErr() || cmd.isErr()) {
    outError = "Failed to allocate HDR linear readback buffers";
    return false;
  }
  RenderGraphBuilder g;
  const auto rHdr = g.declareResource("hdr_src");
  const auto rOut = g.declareResource("hdr_buf");
  const auto pDump = g.declarePass("hdr_dump");
  g.reads(pDump, rHdr, ResourceState::ComputeShaderSampledRead);
  g.writes(pDump, rOut, ResourceState::ComputeShaderWrite);
  g.setExecute(pDump, [&](CommandList& c) {
    const std::array<std::uint32_t, 2> dims{extent.width, extent.height};
    c.bindComputePipeline(readbackPipe);
    c.bindComputeTexture(0, hdr, sampler);
    c.bindComputeStorageBuffer(1, *gpuOut.value());
    c.pushComputeConstant(dims.data(), sizeof(dims));
    c.dispatch((extent.width + 7U) / 8U, (extent.height + 7U) / 8U, 1U);
  });
  const auto pCopy = g.declarePass("hdr_copy");
  g.reads(pCopy, rOut, ResourceState::TransferSource);
  g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(*gpuOut.value(), *readback.value(), bytes); });
  const auto compiled = g.compile();
  if (compiled.isErr()) {
    outError = "Failed to compile HDR linear readback graph";
    return false;
  }
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .hdrColorTarget = &hdr,
            .incomingState = ResourceState::ShaderRead,
            .finalState = ResourceState::ShaderRead},
           {.resource = compiled.value().resourceAt(1), .buffer = gpuOut.value().get()}},
          *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) {
    outError = "Failed to submit HDR linear readback";
    return false;
  }
  outRgba.resize(count);
  std::memcpy(outRgba.data(), readback.value()->mappedData(), bytes);
  return true;
}

bool readbackSurfelMetaHeader(Device& device, Buffer& metaBuf, std::array<std::uint32_t, 16>& outHeader,
                              std::string& outError) {
  constexpr std::size_t kBytes = 16U * sizeof(std::uint32_t);
  auto rb = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = kBytes});
  auto cmd = device.createCommandList();
  if (rb.isErr() || cmd.isErr()) {
    outError = "Failed to allocate surfel meta readback";
    return false;
  }
  RenderGraphBuilder g;
  const auto rMeta = g.declareResource("meta_src");
  const auto pCopy = g.declarePass("meta_copy");
  g.reads(pCopy, rMeta, ResourceState::TransferSource);
  g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(metaBuf, *rb.value(), kBytes, 0U, 0U); });
  const auto compiled = g.compile();
  if (compiled.isErr()) {
    outError = "Failed to compile surfel meta readback graph";
    return false;
  }
  execute(compiled.value(),
          {{.resource = compiled.value().resourceAt(0),
            .incomingState = ResourceState::ComputeShaderRead,
            .finalState = ResourceState::ComputeShaderRead,
            .buffer = &metaBuf}},
          *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) {
    outError = "Failed to submit surfel meta readback";
    return false;
  }
  std::memcpy(outHeader.data(), rb.value()->mappedData(), kBytes);
  return true;
}

std::string formatFrameDirName(int frame) {
  char buf[16];
  std::snprintf(buf, sizeof(buf), "f%04d", frame);
  return std::string(buf);
}

void stripAlphaToRgb(const std::vector<std::array<float, 4>>& rgba, std::vector<float>& outRgb) {
  outRgb.resize(rgba.size() * 3U);
  for (std::size_t i = 0; i < rgba.size(); ++i) {
    outRgb[i * 3U + 0U] = rgba[i][0];
    outRgb[i * 3U + 1U] = rgba[i][1];
    outRgb[i * 3U + 2U] = rgba[i][2];
  }
}

void extractRedChannel(const std::vector<std::array<float, 4>>& rgba, std::vector<float>& outScalar) {
  outScalar.resize(rgba.size());
  for (std::size_t i = 0; i < rgba.size(); ++i) outScalar[i] = rgba[i][0];
}

double meanLuminanceRgb(const std::vector<float>& rgb) noexcept {
  const std::size_t n = rgb.size() / 3U;
  if (n == 0U) return 0.0;
  double sum = 0.0;
  for (std::size_t i = 0; i < n; ++i) {
    sum += 0.2126 * rgb[i * 3U + 0U] + 0.7152 * rgb[i * 3U + 1U] + 0.0722 * rgb[i * 3U + 2U];
  }
  return sum / static_cast<double>(n);
}

}  // namespace

bool parseCaptureVariant(std::string_view text, CaptureVariant& out) noexcept {
  if (text == "W-DDA") {
    out = CaptureVariant::WDda;
    return true;
  }
  if (text == "W-ROMA") {
    out = CaptureVariant::WRoma;
    return true;
  }
  if (text == "S-ROMA") {
    out = CaptureVariant::SRoma;
    return true;
  }
  if (text == "S-ADAPT") {
    out = CaptureVariant::SAdapt;
    return true;
  }
  if (text == "S-DDA") {
    out = CaptureVariant::SDda;
    return true;
  }
  return false;
}

std::string_view captureVariantName(CaptureVariant v) noexcept {
  switch (v) {
    case CaptureVariant::WDda: return "W-DDA";
    case CaptureVariant::WRoma: return "W-ROMA";
    case CaptureVariant::SRoma: return "S-ROMA";
    case CaptureVariant::SAdapt: return "S-ADAPT";
    case CaptureVariant::SDda: return "S-DDA";
  }
  return "unknown";
}

bool parseCaptureFrameList(std::string_view spec, int maxFrames, std::vector<int>& outFrames, std::string& outError) {
  if (maxFrames <= 0) {
    outError = "frames must be > 0";
    return false;
  }
  if (spec.empty()) {
    outFrames = {maxFrames};
    return true;
  }
  std::set<int> unique;
  std::size_t pos = 0;
  while (pos < spec.size()) {
    std::size_t comma = spec.find(',', pos);
    if (comma == std::string_view::npos) comma = spec.size();
    const std::string_view token = spec.substr(pos, comma - pos);
    if (token.empty()) {
      outError = "Empty entry in --capture-frames";
      return false;
    }
    const std::size_t dash = token.find('-');
    auto parseOne = [&](std::string_view s, int& v) -> bool {
      try {
        std::size_t idx = 0;
        const std::string tmp(s);
        v = std::stoi(tmp, &idx);
        return idx == tmp.size() && v >= 1 && v <= maxFrames;
      } catch (...) {
        return false;
      }
    };
    if (dash == std::string_view::npos) {
      int f = 0;
      if (!parseOne(token, f)) {
        outError = "Invalid or out-of-range frame in --capture-frames: " + std::string(token);
        return false;
      }
      unique.insert(f);
    } else {
      int a = 0;
      int b = 0;
      if (!parseOne(token.substr(0, dash), a) || !parseOne(token.substr(dash + 1), b) || a > b) {
        outError = "Invalid frame range in --capture-frames: " + std::string(token);
        return false;
      }
      for (int f = a; f <= b; ++f) unique.insert(f);
    }
    pos = (comma < spec.size()) ? (comma + 1) : spec.size();
  }
  outFrames.assign(unique.begin(), unique.end());
  return !outFrames.empty();
}

bool runGpuCapture(const CaptureRunOptions& opts, CaptureRunSummary& outSummary, std::string& outError) {
  std::string resolvedCamera = opts.camera;
  if (!opts.cameraExplicit && !opts.sceneGuid.empty()) {
    resolvedCamera = "active";
  }
  const std::string resolvedCase =
      !opts.caseName.empty() ? opts.caseName : (!opts.sceneGuid.empty() ? opts.sceneGuid : opts.scene);

  CaptureVariant parsedVariant{};
  const bool hasValidVariant = parseCaptureVariant(opts.variant, parsedVariant);
  // Invalidate any stale manifests at planned leaf targets immediately so early failures never leave prior data valid.
  if (!opts.outRoot.empty() && !resolvedCase.empty() && !resolvedCamera.empty()) {
    if (opts.alignment || opts.alignmentOnly) {
      invalidateManifestIfExists(opts.outRoot / resolvedCase / resolvedCamera / "alignment");
    }
    if (!opts.alignmentOnly && hasValidVariant) {
      const std::string vStr(captureVariantName(parsedVariant));
      if (opts.captureFrames.empty() && opts.frames > 0) {
        invalidateManifestIfExists(opts.outRoot / resolvedCase / resolvedCamera / "gpu" / vStr /
                                   formatFrameDirName(opts.frames));
      } else {
        for (int f : opts.captureFrames) {
          if (f > 0) {
            invalidateManifestIfExists(opts.outRoot / resolvedCase / resolvedCamera / "gpu" / vStr /
                                       formatFrameDirName(f));
          }
        }
      }
    }
  }

  if (opts.sceneExplicit && !opts.sceneGuid.empty()) {
    outError = "--scene and --scene-guid are mutually exclusive";
    return false;
  }
  if (opts.sequence != "static" && opts.sequence != "light-step") {
    outError = "Unsupported --sequence '" + opts.sequence + "' (expected 'static' or 'light-step')";
    return false;
  }
  if (opts.width <= 0 || opts.height <= 0 || opts.frames <= 0 ||
      static_cast<std::uint64_t>(opts.width) * static_cast<std::uint64_t>(opts.height) > 67'108'864ULL) {
    outError = "width, height, and frames must be positive and width*height <= 64M pixels";
    return false;
  }
  if (!std::isfinite(opts.lightScale) || opts.lightScale < 0.0) {
    outError = "light-scale must be finite and >= 0";
    return false;
  }
  if (opts.constantFieldOverride.has_value() &&
      (!std::isfinite(*opts.constantFieldOverride) || *opts.constantFieldOverride < 0.0f)) {
    outError = "constant-field override must be finite and >= 0";
    return false;
  }
  if (opts.outRoot.empty()) {
    outError = "Missing required --out directory";
    return false;
  }

  CaptureVariant variant = parsedVariant;
  if (!opts.alignmentOnly && !hasValidVariant) {
    outError = "Unsupported --variant '" + opts.variant + "'";
    return false;
  }

  std::vector<int> captureFrames = opts.captureFrames;
  if (captureFrames.empty()) captureFrames.push_back(opts.frames);
  for (int f : captureFrames) {
    if (f < 1 || f > opts.frames) {
      outError = "Capture frame " + std::to_string(f) + " out of range [1, " + std::to_string(opts.frames) + "]";
      return false;
    }
  }
  std::sort(captureFrames.begin(), captureFrames.end());
  captureFrames.erase(std::unique(captureFrames.begin(), captureFrames.end()), captureFrames.end());

  // Load and validate the shared ReferenceScene on CPU BEFORE creating any Vulkan Device.
  LoadedReferenceScene loaded{};
  if (!opts.sceneGuid.empty()) {
    if (!loadCatalogReferenceScene(opts.catalogPath, opts.sceneGuid, opts.caseName, resolvedCamera, opts.width,
                                   opts.height, opts.lightScale, loaded, outError)) {
      return false;
    }
  } else {
    if (!loadBuiltInReferenceScene(opts.scene, opts.caseName, resolvedCamera, opts.width, opts.height, opts.lightScale,
                                   opts.partitionThickness, opts.catalogPath, loaded, outError)) {
      return false;
    }
  }

  // Validate area-light GPU capacity up front before allocating Vulkan resources (P0-1).
  std::vector<AreaLightGpu> fullAreaLights;
  if (!convertAreaLightsGpu(loaded.triScene.areaLights, fullAreaLights, outError)) {
    return false;
  }
  // Guard RGBA16F exact integer encoding limit (0..2048) for unlit alignment surface_id pass (P2-3).
  if (opts.alignment || opts.alignmentOnly) {
    for (const auto& surf : loaded.surfaces) {
      if (surf.surfaceId < 0 || surf.surfaceId + 1 > 2048) {
        outError = "Surface ID " + std::to_string(surf.surfaceId) +
                   " exceeds RGBA16F exact integer encoding ceiling (surface_id + 1 <= 2048)";
        return false;
      }
    }
  }

  const auto manifestRes = loadShaderManifest(opts.shaderManifestPath);
  if (manifestRes.isErr()) {
    outError = "Failed to load shader manifest: " + opts.shaderManifestPath.string();
    return false;
  }
  RenderPipelineShaderSet shaders{};
  if (!buildShaderSet(manifestRes.value(), shaders, outError)) return false;

  std::vector<std::uint32_t> readbackSpv;
  if (!readSpirvFile(opts.computeFixtureShaderDir / "hdr_linear_readback.comp.spv", readbackSpv, outError)) {
    return false;
  }

  auto devRes = atlantis::vulkan_backend::createDevice({
      .applicationName = "Atlantis GI Reference Capture (Wave 21B)",
      .enableValidationLayers = opts.enableValidation,
      .enablePresentation = false,
  });
  if (devRes.isErr()) {
    outError = "Failed to create headless Vulkan device";
    return false;
  }
  Device& gpu = *devRes.value();
  const DeviceInfo devInfo = gpu.deviceInfo();
  if (devInfo.gpuName.empty() || devInfo.driverInfo.empty()) {
    outError = "Vulkan device returned empty DeviceInfo provenance (gpuName/driverInfo required by ADR 0404)";
    return false;
  }

  auto pipeRes = SceneRenderPipeline::create(gpu, shaders, false);
  if (pipeRes.isErr()) {
    outError = "Failed to create SceneRenderPipeline";
    return false;
  }
  SceneRenderPipeline pipeline = std::move(pipeRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  if (!outPipe) {
    outError = "Failed to create OutputTransform pipeline";
    return false;
  }
  Pipeline* outPipePtr = outPipe.get();
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  const std::array<ComputeBindingDesc, 2> rbBindings = {{
      {.binding = 0, .type = ComputeDescriptorType::SampledTexture},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto rbPipe = gpu.createComputePipeline({
      .computeShader = {readbackSpv.data(), readbackSpv.size()},
      .bindings = rbBindings,
      .pushConstantSizeBytes = 8,
  });
  if (rbPipe.isErr()) {
    outError = "Failed to create HDR linear readback compute pipeline";
    return false;
  }

  std::unique_ptr<SampledTexture> whiteTex;
  std::unique_ptr<SampledTexture> blackTex;
  if (!uploadSolid2d(gpu, {255, 255, 255, 255}, whiteTex, outError)) return false;
  if (!uploadSolid2d(gpu, {0, 0, 0, 255}, blackTex, outError)) return false;
  auto matSampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  if (matSampler.isErr()) {
    outError = "Failed to create sampler";
    return false;
  }

  auto makeMat = [&](std::array<float, 3> albedo, float metallic, SampledTexture* emissiveTex,
                     std::unique_ptr<Material>& outMat) {
    auto p = gpu.createPipeline({
        .vertexShader = {shaders.pbrDirectLit.vertexSpirv.data(), shaders.pbrDirectLit.vertexSpirv.size()},
        .fragmentShader = {shaders.pbrDirectLit.fragmentSpirv.data(), shaders.pbrDirectLit.fragmentSpirv.size()},
        .vertexInputLayout = pbrLayout60(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 3,
    });
    if (p.isErr()) {
      outError = "Failed to create PbrDirectLit material pipeline";
      return false;
    }
    outMat = std::make_unique<Material>(std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                                        matSampler.value().get(),
                                        std::array<float, 4>{albedo[0], albedo[1], albedo[2], 1.0f}, metallic, 1.0f,
                                        MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f,
                                        std::array<float, 3>{0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
                                        std::array<float, 3>{0.0f, 0.0f, 0.0f}, MaterialAlphaMode::Opaque, 0.0f,
                                        emissiveTex);
    return true;
  };

  // Upload flat-normal world-space surfaces identically to CPU BVH triangles.
  const auto layout = pbrLayout60();
  std::vector<std::unique_ptr<Mesh>> gpuMeshes;
  std::vector<std::unique_ptr<Material>> surfaceMaterials;
  gpuMeshes.reserve(loaded.surfaces.size());
  surfaceMaterials.reserve(loaded.surfaces.size());

  std::unique_ptr<Material> alignMat;
  if (!makeMat({0.0f, 0.0f, 0.0f}, 0.0f, whiteTex.get(), alignMat)) return false;

  const std::array<float, 16> kIdentity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  std::vector<DrawItem> drawItems;
  std::vector<DrawItem> alignDrawItems;
  std::vector<VoxelMeshInstance> voxelInstances;
  drawItems.reserve(loaded.surfaces.size());
  alignDrawItems.reserve(loaded.surfaces.size());
  voxelInstances.reserve(loaded.surfaces.size());

  for (const auto& surf : loaded.surfaces) {
    if (surf.vertices.empty() || surf.indices.empty()) continue;
    const std::size_t vBytes = surf.vertices.size() * sizeof(ReferenceVertex60);
    std::unique_ptr<Mesh> meshPtr;
    if (surf.vertices.size() <= 65535U) {
      std::vector<std::uint16_t> idx16(surf.indices.size());
      for (std::size_t k = 0; k < surf.indices.size(); ++k) {
        idx16[k] = static_cast<std::uint16_t>(surf.indices[k]);
      }
      auto mRes = createMesh(gpu, layout, surf.vertices.data(), vBytes, idx16.data(),
                             static_cast<std::uint32_t>(idx16.size()));
      if (mRes.isErr()) {
        outError = "Failed to create 16-bit GPU mesh for surface " + std::to_string(surf.surfaceId);
        return false;
      }
      meshPtr = std::make_unique<Mesh>(std::move(mRes.value()));
    } else {
      auto mRes = createMesh(gpu, layout, surf.vertices.data(), vBytes, surf.indices.data(),
                             static_cast<std::uint32_t>(surf.indices.size()));
      if (mRes.isErr()) {
        outError = "Failed to create 32-bit GPU mesh for surface " + std::to_string(surf.surfaceId);
        return false;
      }
      meshPtr = std::make_unique<Mesh>(std::move(mRes.value()));
    }

    // Spec 0370 R2: representative_lambert_v1 uses white texture + linearAlbedo (with 1-metal) + metallic=0
    // for valid receivers, and pureMetal -> baseColor=0, metallic=1, pureMetal=true in voxelizer.
    const std::array<float, 3> gpuAlbedo = surf.pureMetal ? std::array<float, 3>{0.0f, 0.0f, 0.0f} : surf.albedo;
    const float gpuMetallic = surf.pureMetal ? 1.0f : 0.0f;
    std::unique_ptr<Material> matPtr;
    if (!makeMat(gpuAlbedo, gpuMetallic, blackTex.get(), matPtr)) return false;

    drawItems.push_back(DrawItem{
        .mesh = meshPtr.get(),
        .material = matPtr.get(),
        .objectToWorld = kIdentity,
    });
    alignDrawItems.push_back(DrawItem{
        .mesh = meshPtr.get(),
        .material = alignMat.get(),
        .objectToWorld = kIdentity,
        .emissiveOverride = {static_cast<float>(surf.surfaceId + 1), 0.0f, 0.0f},
        .hasEmissiveOverride = true,
    });
    voxelInstances.push_back(VoxelMeshInstance{
        .geometry = &surf.pickGeom,
        .worldMatrix = kIdentity,
        .linearAlbedo = surf.albedo,
        .linearEmissive = {0.0f, 0.0f, 0.0f},
        .worldMin = surf.pickGeom.localMin,
        .worldMax = surf.pickGeom.localMax,
        .hasWorldBounds = true,
        .pureMetal = surf.pureMetal,
        .blendTransparent = false,
        .doubleSided = surf.doubleSided,
        .isPureGiCard = false,
    });
    gpuMeshes.push_back(std::move(meshPtr));
    surfaceMaterials.push_back(std::move(matPtr));
  }

  const Extent2D ext{static_cast<unsigned int>(opts.width), static_cast<unsigned int>(opts.height)};
  const ViewCameraState camState{
      loaded.camera.viewMatrix,
      loaded.camera.projectionMatrix,
      loaded.cameraWorldMatrix,
      {static_cast<float>(loaded.camera.eye.x), static_cast<float>(loaded.camera.eye.y),
       static_cast<float>(loaded.camera.eye.z)},
  };

  auto camBuf = gpu.createBuffer(
      {.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  auto alignCamBuf = gpu.createBuffer(
      {.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  auto offscreen = gpu.createOffscreenTarget({.extent = ext, .format = Format::Rgba8Unorm});
  if (camBuf.isErr() || alignCamBuf.isErr() || offscreen.isErr()) {
    outError = "Failed to allocate camera uniform or offscreen render target";
    return false;
  }

  const FrameLightingData zeroLighting{};
  writeCameraUniform(*alignCamBuf.value(), nullptr, loaded.camera, zeroLighting, 0.0f, 16.0f);

  CaptureRunSummary summary{};
  summary.inputId = loaded.inputId;

  // Independent unlit surface-ID alignment pass (zero direct lights, decoupled from GI history).
  if (opts.alignment || opts.alignmentOnly) {
    SceneRenderView alignView;
    pipeline.ensureLiveAttachments(alignView, ext, false, RenderPath::Deferred, true);
    ViewEffectsSettings fx{};
    fx.diffuseGiMode = DiffuseGiMode::Legacy;
    fx.blackSkyBackground = true;
    auto prep = pipeline.prepareLiveView(alignView, LiveViewPrepareInput{
                                                        .extent = ext,
                                                        .targetFormat = Format::Rgba8Unorm,
                                                        .renderPathRequest = RenderPath::Deferred,
                                                        .camera = camState,
                                                        .effects = fx,
                                                        .hasEnvironment = false,
                                                        .hasDirectionalLight = false,
                                                        .drawItems = alignDrawItems,
                                                        .materialsAddedThisFrame = true,
                                                        .sceneGeneration = 100U,
                                                        .cameraIdentity = 1U,
                                                    });
    if (!prep.deferredActive) {
      outError = "Alignment pass failed to activate Deferred path";
      return false;
    }
    auto target = offscreen.value()->acquireTarget();
    auto cmd = gpu.createCommandList();
    if (target.isErr() || cmd.isErr()) {
      outError = "Alignment pass failed to acquire target/command list";
      return false;
    }
    static_cast<void>(pipeline.recordLiveView(alignView, prep, *cmd.value(), *target.value(),
                                              LiveViewRecordBindings{
                                                  .cameraUniformBuffer = *alignCamBuf.value(),
                                                  .outputTransformPipeline = *outPipePtr,
                                                  .drawItems = alignDrawItems,
                                                  .shadowCasterDrawItems = alignDrawItems,
                                                  .finalColorState = ResourceState::TransferSource,
                                              }));
    if (gpu.submit(std::move(cmd.value()), *target.value()).isErr() || gpu.waitIdle().isErr()) {
      outError = "Alignment pass submission failed";
      return false;
    }
    pipeline.commitLiveView(alignView, prep, true);

    std::vector<std::array<float, 4>> hdrRgba;
    if (!readbackLinearHdr(gpu, *rbPipe.value(), *alignView.hdrColorTarget, *alignView.deferredLive.sampler, ext,
                           hdrRgba, outError)) {
      return false;
    }
    std::vector<std::int32_t> gpuIds(hdrRgba.size(), -1);
    for (std::size_t i = 0; i < hdrRgba.size(); ++i) {
      const float r = hdrRgba[i][0];
      if (!std::isfinite(r)) {
        outError = "Non-finite value in alignment HDR readback";
        return false;
      }
      gpuIds[i] = (r >= 0.5f) ? (static_cast<std::int32_t>(std::lround(r)) - 1) : -1;
    }

    TriangleBvh alignBvh;
    if (!alignBvh.build(loaded.triScene.triangles, outError)) return false;
    const auto refIds = renderTriangleSurfaceIds(alignBvh, loaded.camera, opts.width, opts.height);
    const AlignmentDiffReport diff = computeAlignmentDiff(refIds, gpuIds, opts.width, opts.height);

    std::vector<std::uint8_t> diffImg(hdrRgba.size(), 0U);
    for (int y = 0; y < opts.height; ++y) {
      for (int x = 0; x < opts.width; ++x) {
        const std::size_t idx =
            static_cast<std::size_t>(y) * static_cast<std::size_t>(opts.width) + static_cast<std::size_t>(x);
        if (refIds[idx] == gpuIds[idx]) continue;
        bool isBound = false;
        for (int dy = -1; dy <= 1 && !isBound; ++dy) {
          const int ny = y + dy;
          if (ny < 0 || ny >= opts.height) continue;
          for (int dx = -1; dx <= 1; ++dx) {
            if (dx == 0 && dy == 0) continue;
            const int nx = x + dx;
            if (nx < 0 || nx >= opts.width) continue;
            if (refIds[static_cast<std::size_t>(ny) * static_cast<std::size_t>(opts.width) +
                       static_cast<std::size_t>(nx)] != refIds[idx]) {
              isBound = true;
              break;
            }
          }
        }
        diffImg[idx] = isBound ? 1U : 2U;
      }
    }

    const std::filesystem::path alignDir = opts.outRoot / loaded.caseName / loaded.cameraName / "alignment";
    StagedBundleDir stagedAlign;
    if (!stagedAlign.begin(alignDir, outError)) return false;
    const std::filesystem::path& alignWriteDir = stagedAlign.stagingPath();

    CaptureManifest aMan{};
    aMan.input = loaded.inputIdentity;
    aMan.inputId = loaded.inputId;
    aMan.generation.kind = "alignment";
    aMan.generation.gitSha = opts.gitSha;
    aMan.generation.buildConfig = detectBuildConfig();
    aMan.generation.platform = detectPlatform();
    aMan.generation.compiler = detectCompiler();
    aMan.generation.backend = "vulkan_deferred_unlit_id";
    aMan.generation.gpuName = devInfo.gpuName;
    aMan.generation.driverInfo = devInfo.driverInfo;
    aMan.generation.lightShadowPairing = "none";
    aMan.generation.primarySemantic = std::string(kSemanticSurfaceId);
    aMan.alignment = diff;

    CaptureFileEntry fe{};
    if (!writeInt32Array(alignWriteDir / "surface_id.i32.bin", gpuIds, fe, kSemanticSurfaceId, outError)) return false;
    aMan.files.push_back(fe);
    if (!writeUint8Array(alignWriteDir / "id_diff.u8.bin", diffImg, fe, "alignment_id_diff", outError)) return false;
    aMan.files.push_back(fe);
    if (!writeManifestAtomic(alignWriteDir, aMan, outError, loaded.triScene.regionIds)) return false;
    if (!stagedAlign.commit(outError)) return false;

    summary.alignmentReport = diff;
    summary.lastOutputDir = alignDir;
    alignView.retire();
    if (opts.alignmentOnly) {
      outSummary = std::move(summary);
      return true;
    }
  }

  // Real CPU SAT voxelization via production voxelizeStaticScene() (allowDowngrade = false).
  constexpr std::uint64_t kSceneGen = 1U;
  const SceneSurfaceCacheUpload surfaceUpload =
      voxelizeStaticScene(voxelInstances, loaded.nearGridConfig, kSceneGen, /*allowDowngrade=*/false,
                          /*uploadRevision=*/1U);
  if (!surfaceUpload.refusal.empty() || surfaceUpload.surfaceStatic.empty() || surfaceUpload.bomWords.empty() ||
      surfaceUpload.config.romaResolution != 96U) {
    outError = "voxelizeStaticScene failed or downgraded: refusal='" + std::string(surfaceUpload.refusal) +
               "' roma=" + std::to_string(surfaceUpload.config.romaResolution) +
               " records=" + std::to_string(surfaceUpload.surfaceStatic.size());
    return false;
  }
  summary.romaResolution = surfaceUpload.config.romaResolution;
  summary.surfaceRecordCount = static_cast<std::uint32_t>(surfaceUpload.surfaceStatic.size());

  const bool isSurfel =
      (variant == CaptureVariant::SRoma || variant == CaptureVariant::SAdapt || variant == CaptureVariant::SDda);
  const DiffuseGiMode giMode = isSurfel ? DiffuseGiMode::ProbeSurfel : DiffuseGiMode::ProbeWorld;
  const std::uint32_t traceMode = (variant == CaptureVariant::WDda || variant == CaptureVariant::SDda) ? 1U : 0U;
  const bool cosineSupp = (variant == CaptureVariant::SAdapt);
  const float constOverride = opts.constantFieldOverride.value_or(-1.0f);

  struct CapturedFrame {
    int frame = 0;
    std::vector<std::array<float, 4>> rgba;
    std::uint32_t activeSurfels = 0;
    std::uint32_t surfelOverflow = 0;
  };

  struct ReplayStats {
    std::uint32_t activeSurfels = 0;
    std::uint32_t surfelOverflow = 0;
    std::uint32_t surfelCapacity = 0;
    std::array<std::uint32_t, 3> probeDims{};
    float probeSpacing = 0.0f;
    std::array<float, 3> volumeHalfExtents{};
  };

  const int diagFrame = captureFrames.back();
  std::vector<float> diagWw;
  std::vector<float> diagWs;
  std::vector<float> diagSurfelGi;

  auto runFreshSequence = [&](int stopFrame, const std::set<int>& readFrames, WorldProbeDebugMode finalReadMode,
                              bool captureSameStateDiags, std::vector<CapturedFrame>& captured,
                              ReplayStats& stats) -> bool {
    SceneRenderView view;
    pipeline.ensureLiveAttachments(view, ext, false, RenderPath::Deferred, true);
    bool materialsAdded = true;
    for (int f = 1; f <= stopFrame; ++f) {
      bool lightsOn = (opts.lightScale > 0.0);
      DiffuseGiLightingChange lightChange = DiffuseGiLightingChange::None;
      if (opts.sequence == "light-step") {
        lightsOn = (f >= 17 && opts.lightScale > 0.0);
        if (f == 17 && lightsOn) lightChange = DiffuseGiLightingChange::Step;
      }

      const FrameLightingData& activeLighting = lightsOn ? loaded.frameLighting : zeroLighting;
      writeCameraUniform(*camBuf.value(), &pipeline.shadowLightSpaceBuffer(), loaded.camera, activeLighting,
                         loaded.directionalShadowDepthOffset, loaded.directionalShadowWidth);
      const std::span<const AreaLightGpu> activeAreaLights =
          lightsOn ? std::span<const AreaLightGpu>(fullAreaLights) : std::span<const AreaLightGpu>{};
      const bool hasDir = (activeLighting.directionalLightCount > 0U);

      ViewEffectsSettings fx{};
      fx.diffuseGiMode = giMode;
      fx.specularGiMode = SpecularGiMode::Off;
      fx.giQualityTier = GiQualityTier::High;
      fx.blackSkyBackground = true;

      auto prep = pipeline.prepareLiveView(view, LiveViewPrepareInput{
                                                     .extent = ext,
                                                     .targetFormat = Format::Rgba8Unorm,
                                                     .renderPathRequest = RenderPath::Deferred,
                                                     .camera = camState,
                                                     .effects = fx,
                                                     .hasEnvironment = false,
                                                     .hasDirectionalLight = hasDir,
                                                     .drawItems = drawItems,
                                                     .materialsAddedThisFrame = materialsAdded,
                                                     .sceneGeneration = kSceneGen,
                                                     .cameraIdentity = 1U,
                                                     .diffuseGiSurfaceCache = &surfaceUpload,
                                                     .diffuseGiLightingChange = lightChange,
                                                     .diffuseGiAreaLights = activeAreaLights,
                                                 });
      materialsAdded = false;
      if (!prep.deferredActive || !prep.deferredHasProbeWorldGi) {
        outError = "GPU path fell back (deferredActive=" + std::to_string(prep.deferredActive) +
                   " deferredHasProbeWorldGi=" + std::to_string(prep.deferredHasProbeWorldGi) + ")";
        view.retire();
        return false;
      }

      auto& pw = view.deferredLive.probeWorld;
      if (!pw.useSurfaceCache || pw.config.romaResolution != 96U || pw.surfelEnabled != isSurfel ||
          pw.screenProbeEnabled) {
        outError = "Unexpected ProbeWorldGiResources configuration (useSurfaceCache=" +
                   std::to_string(pw.useSurfaceCache) + " roma=" + std::to_string(pw.config.romaResolution) +
                   " surfel=" + std::to_string(pw.surfelEnabled) +
                   " screenProbe=" + std::to_string(pw.screenProbeEnabled) + ")";
        view.retire();
        return false;
      }

      pw.staggeredStride = 1U;
      pw.multiBounceBeta = 0.0f;
      pw.traceMode = traceMode;
      pw.surfelCosineSupplement = cosineSupp;
      const float worldBlend = (constOverride >= 0.0f) ? 0.0f : (pw.dynamicLightingActive ? 0.55f : 0.75f);
      pw.writeParams(pw.makeSceneParams(false, worldBlend, constOverride));
      if (pw.surfelEnabled) {
        pw.writeSurfelParams(pw.makeSurfelParams(loaded.camera.viewMatrix, loaded.camera.projectionMatrix,
                                                 camState.worldPosition, kSceneGen, constOverride, 1.0f,
                                                 prep.deferredHasMotionVectors));
      }
      prep.probeWorldDebugMode = (f == stopFrame) ? finalReadMode : WorldProbeDebugMode::GiOnly;

      {
        auto target = offscreen.value()->acquireTarget();
        auto cmd = gpu.createCommandList();
        if (target.isErr() || cmd.isErr()) {
          outError = "Failed to acquire offscreen target or command list at frame " + std::to_string(f);
          view.retire();
          return false;
        }
        static_cast<void>(pipeline.recordLiveView(view, prep, *cmd.value(), *target.value(),
                                                  LiveViewRecordBindings{
                                                      .cameraUniformBuffer = *camBuf.value(),
                                                      .outputTransformPipeline = *outPipePtr,
                                                      .drawItems = drawItems,
                                                      .shadowCasterDrawItems = drawItems,
                                                      .finalColorState = ResourceState::TransferSource,
                                                  }));
        if (pw.staggeredStride != 1U || pw.multiBounceBeta != 0.0f || pw.traceMode != traceMode ||
            pw.surfelCosineSupplement != cosineSupp) {
          outError = "ProbeWorldGiResources override was mutated during recordLiveView";
          view.retire();
          return false;
        }
        if (gpu.submit(std::move(cmd.value()), *target.value()).isErr() || gpu.waitIdle().isErr()) {
          outError = "Failed to submit GPU frame " + std::to_string(f);
          view.retire();
          return false;
        }
      }
      pipeline.commitLiveView(view, prep, true);

      const bool needReadFrame = (readFrames.count(f) > 0U);
      const bool needFinalStats = (f == stopFrame);
      std::uint32_t frameActiveSurfels = 0U;
      std::uint32_t frameSurfelOverflow = 0U;
      if ((needReadFrame || needFinalStats) && pw.surfelEnabled && pw.surfelMetaBuffer) {
        std::array<std::uint32_t, 16> meta{};
        if (!readbackSurfelMetaHeader(gpu, *pw.surfelMetaBuffer, meta, outError)) {
          view.retire();
          return false;
        }
        frameActiveSurfels = meta[5];
        frameSurfelOverflow = meta[12];
      }

      if (needReadFrame) {
        std::vector<std::array<float, 4>> hdrRgba;
        if (!readbackLinearHdr(gpu, *rbPipe.value(), *view.hdrColorTarget, *view.deferredLive.sampler, ext, hdrRgba,
                               outError)) {
          view.retire();
          return false;
        }
        captured.push_back(CapturedFrame{
            .frame = f,
            .rgba = std::move(hdrRgba),
            .activeSurfels = frameActiveSurfels,
            .surfelOverflow = frameSurfelOverflow,
        });
      }

      if (needFinalStats) {
        stats.probeDims = pw.config.gridDims;
        stats.probeSpacing = pw.config.spacing;
        stats.volumeHalfExtents = pw.config.effectiveHalfExtents();
        stats.surfelCapacity = pw.surfelEnabled ? pw.surfelMaxCount : 0U;
        stats.activeSurfels = frameActiveSurfels;
        stats.surfelOverflow = frameSurfelOverflow;
      }

      if (captureSameStateDiags && f == diagFrame) {
        // Spec 0385 R7 / Spec 0391 D4 / ADR 0416: RAII-scoped read-only freeze on converged Deferred ProbeWorld/ProbeSurfel.
        ProbeWorldGiResources::ScopedReadOnlyDebugFreeze freezeGuard(pw);
        if (!freezeGuard.active()) {
          outError = "Failed to enter readOnlyDebugFreeze (requires converged Deferred ProbeWorld/ProbeSurfel)";
          view.retire();
          return false;
        }
        auto readFrozenDebug = [&](WorldProbeDebugMode mode, std::vector<std::array<float, 4>>& outRgba) -> bool {
          prep.probeWorldDebugMode = mode;
          {
            auto dTarget = offscreen.value()->acquireTarget();
            auto dCmd = gpu.createCommandList();
            if (dTarget.isErr() || dCmd.isErr()) {
              outError = "Failed to acquire target/command list for frozen debug readback";
              return false;
            }
            static_cast<void>(pipeline.recordLiveView(view, prep, *dCmd.value(), *dTarget.value(),
                                                      LiveViewRecordBindings{
                                                          .cameraUniformBuffer = *camBuf.value(),
                                                          .outputTransformPipeline = *outPipePtr,
                                                          .drawItems = drawItems,
                                                          .shadowCasterDrawItems = drawItems,
                                                          .finalColorState = ResourceState::TransferSource,
                                                      }));
            if (gpu.submit(std::move(dCmd.value()), *dTarget.value()).isErr() || gpu.waitIdle().isErr()) {
              outError = "Failed to submit frozen debug readback pass";
              return false;
            }
          }
          return readbackLinearHdr(gpu, *rbPipe.value(), *view.hdrColorTarget, *view.deferredLive.sampler, ext, outRgba,
                                   outError);
        };
        std::vector<std::array<float, 4>> tmpRgba;
        const bool okWw = readFrozenDebug(WorldProbeDebugMode::WorldWeight, tmpRgba);
        if (okWw) extractRedChannel(tmpRgba, diagWw);
        const bool okWs = okWw && readFrozenDebug(WorldProbeDebugMode::ScreenWeight, tmpRgba);
        if (okWs) extractRedChannel(tmpRgba, diagWs);
        const bool okSg =
            okWs && (!isSurfel || readFrozenDebug(WorldProbeDebugMode::ScreenOnlyGi, tmpRgba));
        if (okSg && isSurfel) stripAlphaToRgb(tmpRgba, diagSurfelGi);
        if (!okSg) {
          view.retire();
          return false;
        }
      }
    }
    view.retire();
    return true;
  };

  const std::set<int> primaryFrames(captureFrames.begin(), captureFrames.end());
  std::vector<CapturedFrame> primaryCaps;
  ReplayStats stats{};
  if (!runFreshSequence(opts.frames, primaryFrames, WorldProbeDebugMode::GiOnly, opts.diagnostics, primaryCaps, stats)) {
    return false;
  }

  if (isSurfel && (stats.activeSurfels == 0U || stats.surfelOverflow != 0U)) {
    outError = "Surfel invariant failed: activeSurfels=" + std::to_string(stats.activeSurfels) +
               " overflow=" + std::to_string(stats.surfelOverflow);
    return false;
  }
  summary.activeSurfels = stats.activeSurfels;
  summary.surfelOverflow = stats.surfelOverflow;

  if (opts.diagnostics) {
    for (float w : diagWs) {
      if (w > 0.05f) ++summary.wsCoveredPixels;
    }
    if (isSurfel && summary.wsCoveredPixels == 0U) {
      outError = "Surfel variant produced zero pixels with ws > 0.05";
      return false;
    }
  }

  // Compute CPU primary valid-diffuse mask M so CLI mean_Y reports valid_M luminance rather than background-diluted mean.
  std::vector<std::uint8_t> validPrimaryMask(
      static_cast<std::size_t>(opts.width) * static_cast<std::size_t>(opts.height), 0U);
  {
    TriangleBvh maskBvh;
    if (maskBvh.build(loaded.triScene.triangles, outError)) {
      const double aspect = static_cast<double>(opts.width) / static_cast<double>(opts.height);
      for (int py = 0; py < opts.height; ++py) {
        for (int px = 0; px < opts.width; ++px) {
          const Vec3d dir = loaded.camera.generateRay((px + 0.5) / opts.width, (py + 0.5) / opts.height, aspect);
          const double cosFwd = dir.dot(loaded.camera.forward);
          if (cosFwd <= 1e-8) continue;
          const TriangleHit hit =
              maskBvh.closestHit(loaded.camera.eye, dir, loaded.camera.nearZ / cosFwd, loaded.camera.farZ / cosFwd);
          if (!hit.hit() || hit.materialIndex >= loaded.triScene.materials.size()) continue;
          const Vec3d pos = loaded.camera.eye + dir * hit.t;
          bool isEmit = false;
          for (const auto& al : loaded.triScene.areaLights) {
            if (al.containsEmitterPoint(hit.surfaceId, pos)) {
              isEmit = true;
              break;
            }
          }
          if (isEmit) continue;
          const auto& mat = loaded.triScene.materials[hit.materialIndex];
          if (mat.pureMetal || (!hit.frontFace && !hit.doubleSided)) continue;
          validPrimaryMask[static_cast<std::size_t>(py) * static_cast<std::size_t>(opts.width) +
                           static_cast<std::size_t>(px)] = 1U;
        }
      }
    }
  }

  const std::string variantStr(captureVariantName(variant));
  for (const auto& cap : primaryCaps) {
    const int frameNum = cap.frame;
    std::vector<float> giRgb;
    stripAlphaToRgb(cap.rgba, giRgb);

    const std::filesystem::path fDir =
        opts.outRoot / loaded.caseName / loaded.cameraName / "gpu" / variantStr / formatFrameDirName(frameNum);
    StagedBundleDir stagedFrame;
    if (!stagedFrame.begin(fDir, outError)) return false;
    const std::filesystem::path& writeDir = stagedFrame.stagingPath();

    CaptureManifest man{};
    man.input = loaded.inputIdentity;
    man.inputId = loaded.inputId;
    man.generation.kind = "gpu";
    man.generation.gitSha = opts.gitSha;
    man.generation.buildConfig = detectBuildConfig();
    man.generation.platform = detectPlatform();
    man.generation.compiler = detectCompiler();
    man.generation.backend = "vulkan_deferred_probe_gi";
    man.generation.gpuName = devInfo.gpuName;
    man.generation.driverInfo = devInfo.driverInfo;
    man.generation.variant = variantStr;
    man.generation.frame = frameNum;
    man.generation.totalFrames = opts.frames;
    man.generation.diffuseGiMode = isSurfel ? "ProbeSurfel" : "ProbeWorld";
    man.generation.useSurfaceCache = true;
    man.generation.romaResolution = summary.romaResolution;
    man.generation.probeDims = stats.probeDims;
    man.generation.probeSpacing = stats.probeSpacing;
    man.generation.volumeHalfExtents = stats.volumeHalfExtents;
    if (summary.romaResolution > 0U) {
      const float invN = 2.0f / static_cast<float>(summary.romaResolution);
      man.generation.voxelSizeXyz = {stats.volumeHalfExtents[0] * invN, stats.volumeHalfExtents[1] * invN,
                                     stats.volumeHalfExtents[2] * invN};
    }
    man.generation.staggeredStride = 1U;
    man.generation.multiBounceBeta = 0.0f;
    man.generation.traceMode = traceMode;
    man.generation.surfelEnabled = isSurfel;
    man.generation.screenProbeEnabled = false;
    man.generation.surfelCosineSupplement = cosineSupp;
    man.generation.surfelCapacity = stats.surfelCapacity;
    man.generation.activeSurfels = cap.activeSurfels;
    man.generation.surfelOverflow = cap.surfelOverflow;
    man.generation.fallbackOrDowngrade = false;
    man.generation.lightSequence = opts.sequence;
    man.generation.lightShadowPairing = loaded.gpuLightShadowPairing;
    man.generation.constantFieldOverride = opts.constantFieldOverride;
    man.generation.primarySemantic = std::string(kSemanticDiffuseIndirect);

    CaptureFileEntry fe{};
    if (!writeFloat32Array(writeDir / "gi.f32.bin", giRgb, fe, kSemanticDiffuseIndirect, 3, outError)) return false;
    man.files.push_back(fe);

    if (opts.diagnostics && frameNum == diagFrame) {
      man.generation.diagnosticsReplay = "same_state_frozen";
      if (!writeFloat32Array(writeDir / "ww.f32.bin", diagWw, fe, kSemanticWorldWeight, 1, outError)) return false;
      man.files.push_back(fe);
      if (!writeFloat32Array(writeDir / "ws.f32.bin", diagWs, fe, kSemanticSurfelWeight, 1, outError)) return false;
      man.files.push_back(fe);
      if (isSurfel) {
        if (!writeFloat32Array(writeDir / "surfel_gi.f32.bin", diagSurfelGi, fe, kSemanticSurfelWeighted, 3, outError)) {
          return false;
        }
        man.files.push_back(fe);
      }
    }

    if (!writeManifestAtomic(writeDir, man, outError, loaded.triScene.regionIds)) return false;
    if (!stagedFrame.commit(outError)) return false;
    summary.lastOutputDir = fDir;
    double sumY = 0.0;
    std::size_t validN = 0U;
    for (std::size_t i = 0; i < validPrimaryMask.size(); ++i) {
      if (validPrimaryMask[i] == 0U) continue;
      ++validN;
      sumY += 0.2126 * giRgb[i * 3U + 0U] + 0.7152 * giRgb[i * 3U + 1U] + 0.0722 * giRgb[i * 3U + 2U];
    }
    summary.lastMeanLuminance = (validN > 0U) ? (sumY / static_cast<double>(validN)) : meanLuminanceRgb(giRgb);
  }

  outSummary = std::move(summary);
  return true;
}

bool runCornellGpuCapture(const CaptureRunOptions& opts, CaptureRunSummary& outSummary, std::string& outError) {
  return runGpuCapture(opts, outSummary, outError);
}

}  // namespace atlantis::gi_reference
