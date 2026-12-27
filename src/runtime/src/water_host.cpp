#include <atlantis/runtime/water_host.h>

#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/frustum_culling.h>
#include <atlantis/renderer/planar_reflection.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <fstream>
#include <numeric>

namespace atlantis::runtime {

namespace {

[[nodiscard]] std::vector<std::uint32_t> loadSpirvWords(const std::string& path) {
  if (path.empty()) return {};
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in) return {};
  const auto bytes = in.tellg();
  if (bytes <= 0 || (bytes % 4) != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4u);
  in.seekg(0, std::ios::beg);
  if (!in.read(reinterpret_cast<char*>(words.data()), bytes)) return {};
  return words;
}

[[nodiscard]] bool finite2(const std::array<float, 2>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]);
}

[[nodiscard]] bool finite3(const std::array<float, 3>& v) noexcept {
  return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]);
}

[[nodiscard]] bool nonNegFinite3(const std::array<float, 3>& v) noexcept {
  return finite3(v) && v[0] >= 0.0f && v[1] >= 0.0f && v[2] >= 0.0f;
}

}  // namespace

void WaterHost::setShaderPaths(std::string waterVertexSpirvPath, std::string waterFragmentSpirvPath,
                               std::string copyVertexSpirvPath, std::string copyFragmentSpirvPath,
                               std::string waterGiFragmentSpirvPath) {
  waterVertexSpirvPath_ = std::move(waterVertexSpirvPath);
  waterFragmentSpirvPath_ = std::move(waterFragmentSpirvPath);
  waterGiFragmentSpirvPath_ = std::move(waterGiFragmentSpirvPath);
  copyVertexSpirvPath_ = std::move(copyVertexSpirvPath);
  copyFragmentSpirvPath_ = std::move(copyFragmentSpirvPath);
  initFailed_ = false;
}

bool WaterHost::setWaterSurfaces(std::span<const WaterSurfaceCommand> commands) {
  if (commands.size() > kMaxWaterSurfaces) return false;
  for (const WaterSurfaceCommand& cmd : commands) {
    if (!finite3(cmd.position) || !finite3(cmd.eulerRadians) || !finite2(cmd.halfExtents)) return false;
    if (cmd.halfExtents[0] <= 0.0f || cmd.halfExtents[1] <= 0.0f) return false;
    if (!nonNegFinite3(cmd.shallowColor) || !nonNegFinite3(cmd.deepColor) || !nonNegFinite3(cmd.foamColor)) {
      return false;
    }
    if (!std::isfinite(cmd.shallowDepthMeters) || cmd.shallowDepthMeters < 0.0f) return false;
    if (!std::isfinite(cmd.maxOpacity) || cmd.maxOpacity < 0.0f || cmd.maxOpacity > 1.0f) return false;
    if (!std::isfinite(cmd.foamIntensity) || cmd.foamIntensity < 0.0f) return false;
    if (!std::isfinite(cmd.depthAbsorption) || cmd.depthAbsorption < 0.0f) return false;
    if (!std::isfinite(cmd.foamDepthMeters) || cmd.foamDepthMeters < 0.0f) return false;
    if (!std::isfinite(cmd.foamScale) || cmd.foamScale < 0.0f) return false;
    if (!std::isfinite(cmd.shoreWashSpeed)) return false;
    if (!std::isfinite(cmd.waveScale) || cmd.waveScale < 0.0f) return false;
    if (!std::isfinite(cmd.waveStrength) || cmd.waveStrength < 0.0f) return false;
    if (!std::isfinite(cmd.waveSpeed)) return false;
    if (!std::isfinite(cmd.vertexWaveAmplitude) || cmd.vertexWaveAmplitude < 0.0f) return false;
    if (!finite2(cmd.flowDirection)) return false;
    if (!std::isfinite(cmd.refractionStrength) || cmd.refractionStrength < 0.0f) return false;
    if (!std::isfinite(cmd.fresnelBias) || cmd.fresnelBias < 0.0f || cmd.fresnelBias > 1.0f) return false;
    if (!std::isfinite(cmd.roughness) || cmd.roughness < 0.0f || cmd.roughness > 1.0f) return false;
    if (!std::isfinite(cmd.sunSpecularStrength) || cmd.sunSpecularStrength < 0.0f) return false;
    if (!std::isfinite(cmd.timeSeconds)) return false;
    if (!std::isfinite(cmd.edgeFadeDepth) || cmd.edgeFadeDepth < 0.0f) return false;
    if (!std::isfinite(cmd.reflectionStrength) || cmd.reflectionStrength < 0.0f || cmd.reflectionStrength > 1.0f) {
      return false;
    }
    if (!std::isfinite(cmd.reflectionMaxDistance) || cmd.reflectionMaxDistance <= 0.0f) return false;
    if (!std::isfinite(cmd.reflectionThickness) || cmd.reflectionThickness <= 0.0f) return false;
    if (!std::isfinite(cmd.reflectionDistortion) || cmd.reflectionDistortion < 0.0f ||
        cmd.reflectionDistortion > 1.0f) {
      return false;
    }
  }
  commands_.assign(commands.begin(), commands.end());
  return true;
}

void WaterHost::clearWaterSurfaces() noexcept { commands_.clear(); }

void WaterHost::composeSurfaceTransform(const std::array<float, 3>& position,
                                        const std::array<float, 3>& eulerRadians,
                                        const std::array<float, 2>& halfExtents,
                                        std::array<float, 16>& outSurfaceToWorld) noexcept {
  // Matches world::Transform (Ry * Rx * Rz) and DecalHost::composeObbTransforms.
  const float cx = std::cos(eulerRadians[0]);
  const float sx = std::sin(eulerRadians[0]);
  const float cy = std::cos(eulerRadians[1]);
  const float sy = std::sin(eulerRadians[1]);
  const float cz = std::cos(eulerRadians[2]);
  const float sz = std::sin(eulerRadians[2]);

  const float r00 = cy * cz + sy * sx * sz;
  const float r10 = cx * sz;
  const float r20 = -sy * cz + cy * sx * sz;

  const float r01 = -cy * sz + sy * sx * cz;
  const float r11 = cx * cz;
  const float r21 = sy * sz + cy * sx * cz;

  const float r02 = sy * cx;
  const float r12 = -sx;
  const float r22 = cy * cx;

  // Unit XZ plane [-0.5, +0.5]^2 scaled by (2*halfExtents.x, 1, 2*halfExtents.y).
  const float sx2 = 2.0f * halfExtents[0];
  const float sz2 = 2.0f * halfExtents[1];

  outSurfaceToWorld = {
      r00 * sx2,   r10 * sx2,   r20 * sx2,   0.0f,
      r01,         r11,         r21,         0.0f,
      r02 * sz2,   r12 * sz2,   r22 * sz2,   0.0f,
      position[0], position[1], position[2], 1.0f,
  };
}

std::vector<atlantis::renderer::WaterSurfaceGpuRecord> WaterHost::buildPreparedRecords(
    const std::optional<std::array<float, 16>>& primaryFrustumClip) const {
  std::vector<atlantis::renderer::WaterSurfaceGpuRecord> out;
  if (commands_.empty()) return out;

  std::vector<std::size_t> order(commands_.size());
  std::iota(order.begin(), order.end(), 0u);
  std::stable_sort(order.begin(), order.end(), [&](std::size_t a, std::size_t b) {
    return commands_[a].sortOrder < commands_[b].sortOrder;
  });

  out.reserve(order.size());
  for (const std::size_t idx : order) {
    const WaterSurfaceCommand& cmd = commands_[idx];
    std::array<float, 16> surfaceToWorld{};
    composeSurfaceTransform(cmd.position, cmd.eulerRadians, cmd.halfExtents, surfaceToWorld);
    if (primaryFrustumClip.has_value()) {
      const float padY = std::max(cmd.vertexWaveAmplitude, 0.05f);
      const atlantis::renderer::MeshLocalBounds localBounds{
          .minimum = {-0.5f, -padY, -0.5f},
          .maximum = {+0.5f, +padY, +0.5f},
      };
      if (!atlantis::renderer::overlapsViewFrustum(*primaryFrustumClip, surfaceToWorld, localBounds)) {
        continue;
      }
    }

    atlantis::renderer::WaterSurfaceGpuRecord rec{};
    rec.surfaceToWorld = surfaceToWorld;
    rec.shallowColorAndDepth = {cmd.shallowColor[0], cmd.shallowColor[1], cmd.shallowColor[2], cmd.shallowDepthMeters};
    rec.deepColorAndOpacity = {cmd.deepColor[0], cmd.deepColor[1], cmd.deepColor[2], cmd.maxOpacity};
    rec.foamColorAndIntensity = {cmd.foamColor[0], cmd.foamColor[1], cmd.foamColor[2], cmd.foamIntensity};
    rec.absorptionAndFoam = {cmd.depthAbsorption, cmd.foamDepthMeters, cmd.foamScale, cmd.shoreWashSpeed};
    rec.waveParams = {cmd.waveScale, cmd.waveStrength, cmd.waveSpeed, cmd.vertexWaveAmplitude};
    rec.flowAndOptics = {cmd.flowDirection[0], cmd.flowDirection[1], cmd.refractionStrength, cmd.fresnelBias};
    rec.lightingAndTime = {cmd.roughness, cmd.sunSpecularStrength, cmd.timeSeconds, cmd.edgeFadeDepth};
    rec.reflectionParams = {cmd.reflectionStrength, cmd.reflectionMaxDistance, cmd.reflectionThickness,
                            cmd.reflectionDistortion};
    out.push_back(rec);
  }
  return out;
}

bool WaterHost::ensureBaseGpuResources(atlantis::rhi::Device& device) {
  if (waterPipeline_) return true;

  const std::vector<std::uint32_t> waterVert = loadSpirvWords(waterVertexSpirvPath_);
  const std::vector<std::uint32_t> waterFrag = loadSpirvWords(waterFragmentSpirvPath_);
  const std::vector<std::uint32_t> copyVert = loadSpirvWords(copyVertexSpirvPath_);
  const std::vector<std::uint32_t> copyFrag = loadSpirvWords(copyFragmentSpirvPath_);
  if (waterVert.empty() || waterFrag.empty() || copyVert.empty() || copyFrag.empty()) {
    ATLANTIS_LOG_WARN("WaterHost: water_surface or copy SPIR-V missing; water surfaces disabled");
    initFailed_ = true;
    return false;
  }

  auto lin = device.createSampler({
      .filter = atlantis::rhi::Filter::Linear,
      .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
      .debugName = ATL_DEBUG_NAME("water_linear_sampler"),
  });
  auto near = device.createSampler({
      .filter = atlantis::rhi::Filter::Nearest,
      .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
      .debugName = ATL_DEBUG_NAME("water_nearest_sampler"),
  });
  if (lin.isErr() || near.isErr()) {
    initFailed_ = true;
    return false;
  }

  const std::vector<float> gridVerts = atlantis::renderer::waterSurfaceGridVertices();
  const std::vector<std::uint16_t> gridIndices = atlantis::renderer::waterSurfaceGridIndices();
  auto vb = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Vertex,
      .sizeBytes = gridVerts.size() * sizeof(float),
      .debugName = ATL_DEBUG_NAME("water_grid_vb"),
  });
  auto ib = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Index,
      .sizeBytes = gridIndices.size() * sizeof(std::uint16_t),
      .indexType = atlantis::rhi::IndexType::Uint16,
      .debugName = ATL_DEBUG_NAME("water_grid_ib"),
  });
  auto ssbo = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Storage,
      .sizeBytes = static_cast<std::size_t>(kMaxWaterSurfaces) * sizeof(atlantis::renderer::WaterSurfaceGpuRecord),
      .debugName = ATL_DEBUG_NAME("water_surface_instances"),
  });
  if (vb.isErr() || ib.isErr() || ssbo.isErr()) {
    initFailed_ = true;
    return false;
  }
  std::memcpy(vb.value()->mappedData(), gridVerts.data(), gridVerts.size() * sizeof(float));
  std::memcpy(ib.value()->mappedData(), gridIndices.data(), gridIndices.size() * sizeof(std::uint16_t));

  const atlantis::rhi::VertexInputLayout fullscreenLayout{
      sizeof(float) * 2u, {{0u, 0u, atlantis::rhi::VertexAttributeFormat::Float2}}};
  const std::array<atlantis::rhi::SpecializationConstant, 1> exactLoadSpec{
      atlantis::rhi::SpecializationConstant{.constantId = 0u, .value = 1u}};

  auto copyPipe = device.createPipeline({
      .vertexShader = {copyVert.data(), copyVert.size()},
      .fragmentShader = {copyFrag.data(), copyFrag.size()},
      .vertexInputLayout = fullscreenLayout,
      .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = 0u,
      .sampledTextureBindingCount = 1u,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .fragmentSpecializationConstants = exactLoadSpec,
      .debugName = ATL_DEBUG_NAME("pipeline:water_surface_copy"),
  });
  auto blendCopyPipe = device.createPipeline({
      .vertexShader = {copyVert.data(), copyVert.size()},
      .fragmentShader = {copyFrag.data(), copyFrag.size()},
      .vertexInputLayout = fullscreenLayout,
      .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
      .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 0u,
      .sampledTextureBindingCount = 1u,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = true,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .fragmentSpecializationConstants = exactLoadSpec,
      .debugName = ATL_DEBUG_NAME("pipeline:water_surface_blend_copy"),
  });
  auto waterPipe = device.createPipeline({
      .vertexShader = {waterVert.data(), waterVert.size()},
      .fragmentShader = {waterFrag.data(), waterFrag.size()},
      .vertexInputLayout = atlantis::renderer::waterSurfaceVertexInputLayout(),
      .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(atlantis::renderer::WaterSurfacePushConstants),
      .sampledTextureBindingCount = 3u,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .colorBlendMode = atlantis::rhi::ColorBlendMode::AlphaBlend,
      .cullMode = atlantis::rhi::CullMode::None,
      .hasVertexStorageBuffer = true,
      .fragmentStorageBufferCount = 1u,
      .debugName = ATL_DEBUG_NAME("pipeline:water_surface"),
  });
  if (copyPipe.isErr() || blendCopyPipe.isErr() || waterPipe.isErr()) {
    initFailed_ = true;
    return false;
  }

  // Spec 0314 / ADR 0348: 1x1x6 RGBA8 fallback cubemap (24 B VRAM) bound at slot 3 when EnvironmentLighting is absent.
  auto fallbackCube = device.createSampledTexture({
      .extent = {1u, 1u},
      .format = atlantis::rhi::SampledTextureFormat::Rgba8Unorm,
      .dimension = atlantis::rhi::SampledTextureDimension::TextureCube,
      .mipLevelCount = 1u,
      .debugName = ATL_DEBUG_NAME("water_fallback_env_cube"),
  });
  constexpr std::size_t kFallbackCubeBytes = 6u * 4u;
  auto cubeStaging = device.createBuffer({
      .purpose = atlantis::rhi::BufferPurpose::Staging,
      .sizeBytes = kFallbackCubeBytes,
      .debugName = ATL_DEBUG_NAME("water_fallback_env_cube_staging"),
  });
  auto uploadTarget = device.createOffscreenTarget({
      .extent = {1u, 1u},
      .debugName = ATL_DEBUG_NAME("water_fallback_cube_upload_target"),
  });
  auto uploadCmd = device.createCommandList();
  if (fallbackCube.isErr() || cubeStaging.isErr() || uploadTarget.isErr() || uploadCmd.isErr()) {
    initFailed_ = true;
    return false;
  }
  std::memset(cubeStaging.value()->mappedData(), 0, kFallbackCubeBytes);
  auto borrowedUploadTarget = uploadTarget.value()->acquireTarget();
  if (borrowedUploadTarget.isErr()) {
    initFailed_ = true;
    return false;
  }
  std::array<atlantis::rhi::SampledTextureUploadRegion, 6> cubeRegions{};
  for (std::uint32_t face = 0u; face < 6u; ++face) {
    cubeRegions[face] = atlantis::rhi::SampledTextureUploadRegion{
        .bufferOffsetBytes = static_cast<std::size_t>(face) * 4u,
        .mipLevel = 0u,
        .arrayLayer = face,
        .extent = {1u, 1u},
    };
  }
  atlantis::render_graph::RenderGraphBuilder cubeBuilder;
  const auto cubeRes = cubeBuilder.declareResource("water-fallback-cube-upload");
  const auto cubePass = cubeBuilder.declarePass("water-fallback-cube-upload");
  cubeBuilder.writes(cubePass, cubeRes, atlantis::rhi::ResourceState::TransferDestination);
  atlantis::rhi::Buffer& cubeStagingRef = *cubeStaging.value();
  atlantis::rhi::SampledTexture& cubeDestRef = *fallbackCube.value();
  cubeBuilder.setExecute(cubePass, [&cubeStagingRef, &cubeDestRef, cubeRegions](atlantis::rhi::CommandList& cmd) {
    cmd.copyBufferToTexture(cubeStagingRef, cubeDestRef, cubeRegions);
  });
  auto cubeCompiled = cubeBuilder.compile();
  if (cubeCompiled.isErr()) {
    initFailed_ = true;
    return false;
  }
  atlantis::render_graph::execute(cubeCompiled.value(),
                                  {{.resource = cubeCompiled.value().resourceAt(0),
                                    .sampledTexture = &cubeDestRef,
                                    .finalState = atlantis::rhi::ResourceState::ShaderRead}},
                                  *uploadCmd.value());
  if (device.submit(std::move(uploadCmd.value()), *borrowedUploadTarget.value()).isErr() || device.waitIdle().isErr()) {
    initFailed_ = true;
    return false;
  }

  std::unique_ptr<atlantis::rhi::Pipeline> waterGiPipe;
  if (const std::vector<std::uint32_t> waterGiFrag = loadSpirvWords(waterGiFragmentSpirvPath_);
      !waterGiFrag.empty()) {
    auto giPipe = device.createPipeline({
        .vertexShader = {waterVert.data(), waterVert.size()},
        .fragmentShader = {waterGiFrag.data(), waterGiFrag.size()},
        .vertexInputLayout = atlantis::renderer::waterSurfaceVertexInputLayout(),
        .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = sizeof(atlantis::renderer::WaterSurfacePushConstants),
        .sampledTextureBindingCount = 3u,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .colorBlendMode = atlantis::rhi::ColorBlendMode::AlphaBlend,
        .cullMode = atlantis::rhi::CullMode::None,
        .hasVertexStorageBuffer = true,
        .fragmentStorageBufferCount = 3u,
        .debugName = ATL_DEBUG_NAME("pipeline:water_surface_gi"),
    });
    if (giPipe.isOk()) waterGiPipe = std::move(giPipe.value());
  }

  linearSampler_ = std::move(lin.value());
  nearestSampler_ = std::move(near.value());
  fallbackEnvironmentCube_ = std::move(fallbackCube.value());
  gridVertexBuffer_ = std::move(vb.value());
  gridIndexBuffer_ = std::move(ib.value());
  instanceBuffer_ = std::move(ssbo.value());
  copyPipeline_ = std::move(copyPipe.value());
  blendCopyPipeline_ = std::move(blendCopyPipe.value());
  waterPipeline_ = std::move(waterPipe.value());
  waterGiPipeline_ = std::move(waterGiPipe);
  return true;
}

bool WaterHost::ensureTargets(atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent,
                              bool needBlendContinuation) {
  const bool extentChanged = targetExtent_.width != extent.width || targetExtent_.height != extent.height;
  if (extentChanged) {
    if (waterHdrTarget_ || blendContinuationTarget_) {
      static_cast<void>(device.waitIdle());
      waterHdrTarget_.reset();
      blendContinuationTarget_.reset();
    }
    targetExtent_ = extent;
  }
  if (!waterHdrTarget_) {
    auto hdr = device.createHdrColorTarget({
        .extent = extent,
        .format = atlantis::rhi::HdrFormat::Rgba16Float,
        .debugName = ATL_DEBUG_NAME("water_surface_hdr"),
    });
    if (hdr.isErr()) return false;
    waterHdrTarget_ = std::move(hdr.value());
  }
  if (needBlendContinuation && !blendContinuationTarget_) {
    auto cont = device.createHdrColorTarget({
        .extent = extent,
        .format = atlantis::rhi::HdrFormat::Rgba16Float,
        .debugName = ATL_DEBUG_NAME("water_surface_blend_hdr"),
    });
    if (cont.isErr()) return false;
    blendContinuationTarget_ = std::move(cont.value());
  }
  return true;
}

std::optional<atlantis::renderer::WaterSurfacesInput> WaterHost::prepareForFrame(
    atlantis::rhi::Device& device, atlantis::rhi::Extent2D extent, const std::array<float, 16>& cameraView,
    const std::array<float, 16>& cameraProjection, const std::optional<std::array<float, 16>>& primaryFrustumClip,
    bool needBlendContinuation, atlantis::rhi::HdrColorTarget* externalTransientHdr) {
  if (commands_.empty() || initFailed_ || extent.width == 0u || extent.height == 0u) return std::nullopt;

  const std::vector<atlantis::renderer::WaterSurfaceGpuRecord> records = buildPreparedRecords(primaryFrustumClip);
  if (records.empty()) return std::nullopt;

  if (!ensureBaseGpuResources(device)) return std::nullopt;
  if (externalTransientHdr == nullptr && !ensureTargets(device, extent, needBlendContinuation)) return std::nullopt;

  std::memcpy(instanceBuffer_->mappedData(), records.data(),
              records.size() * sizeof(atlantis::renderer::WaterSurfaceGpuRecord));

  atlantis::renderer::WaterSurfacePushConstants push{};
  push.inverseRelativeProjection = atlantis::renderer::inverseRelativeProjection(cameraView, cameraProjection);
  push.inverseExtent = {1.0f / static_cast<float>(extent.width), 1.0f / static_cast<float>(extent.height)};
  push.firstInstance = 0u;
  push.flags = 0u;

  atlantis::rhi::HdrColorTarget* hdrPtr = externalTransientHdr != nullptr ? externalTransientHdr : waterHdrTarget_.get();
  atlantis::rhi::HdrColorTarget* contPtr =
      needBlendContinuation ? (externalTransientHdr != nullptr ? externalTransientHdr : blendContinuationTarget_.get())
                            : nullptr;
  return atlantis::renderer::WaterSurfacesInput{
      .hdrTarget = *hdrPtr,
      .blendContinuation = contPtr,
      .copyPipeline = *copyPipeline_,
      .blendCopyPipeline = needBlendContinuation ? blendCopyPipeline_.get() : nullptr,
      .waterPipeline = *waterPipeline_,
      .linearSampler = *linearSampler_,
      .depthSampler = *nearestSampler_,
      .gridVertexBuffer = *gridVertexBuffer_,
      .gridIndexBuffer = *gridIndexBuffer_,
      .instanceStorageBuffer = *instanceBuffer_,
      .fallbackEnvironmentCube = fallbackEnvironmentCube_.get(),
      .fallbackEnvironmentSampler = linearSampler_.get(),
      .pushConstants = push,
      .instanceCount = static_cast<std::uint32_t>(records.size()),
      .waterGiPipeline = waterGiPipeline_.get(),
  };
}

void WaterHost::releaseGpuResources(atlantis::rhi::Device* device) noexcept {
  if (device != nullptr) static_cast<void>(device->waitIdle());
  blendContinuationTarget_.reset();
  waterHdrTarget_.reset();
  waterGiPipeline_.reset();
  waterPipeline_.reset();
  blendCopyPipeline_.reset();
  copyPipeline_.reset();
  instanceBuffer_.reset();
  gridIndexBuffer_.reset();
  gridVertexBuffer_.reset();
  fallbackEnvironmentCube_.reset();
  nearestSampler_.reset();
  linearSampler_.reset();
  targetExtent_ = {};
  initFailed_ = false;
}

}  // namespace atlantis::runtime
