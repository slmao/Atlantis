#include <atlantis/renderer/volumetric_fog.h>

#include <atlantis/profile.h>
#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/renderer/scene_render_pipeline.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <fstream>
#include <vector>

namespace atlantis::renderer {

namespace {

std::vector<std::uint32_t> readSpirvWords(const std::filesystem::path& path) {
  std::ifstream stream(path, std::ios::binary | std::ios::ate);
  if (!stream) return {};
  const auto size = stream.tellg();
  if (size <= 0 || size % 4 != 0) return {};
  std::vector<std::uint32_t> words(static_cast<std::size_t>(size) / 4);
  stream.seekg(0);
  if (!stream.read(reinterpret_cast<char*>(words.data()), size)) return {};
  return words;
}

std::array<float, 16> multiply4x4(const std::array<float, 16>& a, const std::array<float, 16>& b) noexcept {
  std::array<float, 16> out{};
  for (std::size_t col = 0; col < 4; ++col) {
    for (std::size_t row = 0; row < 4; ++row) {
      float sum = 0.0f;
      for (std::size_t k = 0; k < 4; ++k) sum += a[k * 4 + row] * b[col * 4 + k];
      out[col * 4 + row] = sum;
    }
  }
  return out;
}

bool isCameraCut(const std::array<float, 16>& prevWorld, const std::array<float, 16>& currWorld) noexcept {
  const float dx = currWorld[12] - prevWorld[12];
  const float dy = currWorld[13] - prevWorld[13];
  const float dz = currWorld[14] - prevWorld[14];
  if (dx * dx + dy * dy + dz * dz > 16.0f) return true;  // > 4 m jump
  const float fwdDot =
      currWorld[8] * prevWorld[8] + currWorld[9] * prevWorld[9] + currWorld[10] * prevWorld[10];
  const float upDot =
      currWorld[4] * prevWorld[4] + currWorld[5] * prevWorld[5] + currWorld[6] * prevWorld[6];
  return fwdDot < 0.866f || upDot < 0.866f;  // > 30 deg turn
}

}  // namespace

bool VolumetricFogResources::prepare(rhi::Device& device, const RenderPipelineShaderSet& shaders, rhi::Extent2D ext,
                                     bool isolated) {
  retire();
  if (ext.width == 0U || ext.height == 0U) {
    refusal = "volumetric-fog-extent";
    unavailable = true;
    return false;
  }

  const auto caps = device.computeCapabilities();
  if (!caps.supported || caps.maxPerStageDescriptorStorageBuffers < 5U ||
      caps.maxPerStageDescriptorSampledImages < 2U) {
    refusal = "volumetric-fog-unsupported";
    unavailable = true;
    return false;
  }

  const auto* injectPath = shaders.findComputeArtifact("volumetric_fog/inject");
  const auto* integratePath = shaders.findComputeArtifact("volumetric_fog/integrate");
  const auto* composeArt = shaders.findArtifact("volumetric_fog/compose");
  if (!injectPath || !integratePath || !composeArt) {
    refusal = "volumetric-fog-shader";
    unavailable = true;
    return false;
  }

  const auto injectWords = readSpirvWords(*injectPath);
  const auto integrateWords = readSpirvWords(*integratePath);
  const auto composeVertWords = readSpirvWords(composeArt->vertexSpirv);
  const auto composeFragWords = readSpirvWords(composeArt->fragmentSpirv);
  if (injectWords.empty() || integrateWords.empty() || composeVertWords.empty() || composeFragWords.empty()) {
    refusal = "volumetric-fog-shader";
    unavailable = true;
    return false;
  }

  const std::array<rhi::ComputeBindingDesc, 9> injectBindings = {{
      {.binding = 0, .type = rhi::ComputeDescriptorType::UniformBuffer},
      {.binding = 1, .type = rhi::ComputeDescriptorType::SampledTexture},
      {.binding = 2, .type = rhi::ComputeDescriptorType::SampledTexture},
      {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 7, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 8, .type = rhi::ComputeDescriptorType::StorageBuffer},
  }};
  auto injPipe = device.createComputePipeline({
      .computeShader = {.spirvWords = injectWords.data(), .wordCount = injectWords.size()},
      .bindings = injectBindings,
      .pushConstantSizeBytes = 0,
      .debugName = ATL_DEBUG_NAME("volumetric_fog_inject"),
  });

  const std::array<rhi::ComputeBindingDesc, 3> integrateBindings = {{
      {.binding = 0, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
  }};
  auto intPipe = device.createComputePipeline({
      .computeShader = {.spirvWords = integrateWords.data(), .wordCount = integrateWords.size()},
      .bindings = integrateBindings,
      .pushConstantSizeBytes = 0,
      .debugName = ATL_DEBUG_NAME("volumetric_fog_integrate"),
  });

  auto cmpPipe = device.createPipeline({
      .vertexShader = {.spirvWords = composeVertWords.data(), .wordCount = composeVertWords.size()},
      .fragmentShader = {.spirvWords = composeFragWords.data(), .wordCount = composeFragWords.size()},
      .vertexInputLayout = {.strideBytes = 2 * sizeof(float),
                            .attributes = {{.location = 0,
                                            .offsetBytes = 0,
                                            .format = rhi::VertexAttributeFormat::Float2}}},
      .colorFormat = rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(VolumetricFogComposePush),
      .sampledTextureBindingCount = 1U,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .colorBlendMode = rhi::ColorBlendMode::PremultipliedAlpha,
      .isolatedBindingsOnly = isolated,
      .fragmentStorageBufferCount = 1U,
      .debugName = ATL_DEBUG_NAME("volumetric_fog_compose"),
  });

  auto smp = device.createSampler({.filter = rhi::Filter::Nearest,
                                   .addressMode = rhi::AddressMode::ClampToEdge,
                                   .debugName = ATL_DEBUG_NAME("volumetric_fog_depth_sampler")});

  if (injPipe.isErr() || intPipe.isErr() || cmpPipe.isErr() || smp.isErr()) {
    refusal = "volumetric-fog-pipeline";
    unavailable = true;
    return false;
  }

  extent = ext;
  grid = computeVolumetricFogGridDims(ext);
  rhi::AllocationLimit budget{kVolumetricFogBudget};

  auto allocBuf = [&](std::unique_ptr<rhi::Buffer>& out, rhi::BufferPurpose purpose, rhi::BufferMemoryUsage mem,
                      std::size_t sizeBytes, std::string_view name) -> std::string_view {
    (void)name;
    auto res = device.createBuffer({.purpose = purpose,
                                    .sizeBytes = std::max<std::size_t>(sizeBytes, 16U),
                                    .memoryUsage = mem,
                                    .debugName = ATL_DEBUG_NAME(name),
                                    .allocation = &budget});
    if (res.isErr()) {
      return res.error() == rhi::BufferCreateError::BudgetExceeded ? "volumetric-fog-budget"
                                                                   : "volumetric-fog-allocation";
    }
    budget.maxBytes -= budget.committedBytes;
    bytes += budget.committedBytes;
    out = std::move(res.value());
    return {};
  };

  const std::size_t froxelBytes = static_cast<std::size_t>(grid.x) * grid.y * grid.z * 8U;  // uint2 packed fp16x4
  std::string_view err = allocBuf(scatteringBuffers[0], rhi::BufferPurpose::StorageReadWrite,
                                  rhi::BufferMemoryUsage::DeviceLocal, froxelBytes, "volumetric_fog_scatter_0");
  if (err.empty()) {
    err = allocBuf(scatteringBuffers[1], rhi::BufferPurpose::StorageReadWrite,
                   rhi::BufferMemoryUsage::DeviceLocal, froxelBytes, "volumetric_fog_scatter_1");
  }
  if (err.empty()) {
    err = allocBuf(integratedBuffer, rhi::BufferPurpose::StorageReadWrite,
                   rhi::BufferMemoryUsage::DeviceLocal, froxelBytes, "volumetric_fog_integrated");
  }
  if (err.empty()) {
    err = allocBuf(paramsBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   sizeof(VolumetricFogParamsGpu), "volumetric_fog_params");
  }
  if (err.empty()) {
    err = allocBuf(dummyWorldParamsBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   2U * sizeof(WorldProbeParamsGpu), "volumetric_fog_dummy_wp_params");
  }
  if (err.empty()) {
    err = allocBuf(dummyWorldSlotBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   sizeof(WorldProbeSlotGpu), "volumetric_fog_dummy_wp_slot");
  }
  if (!err.empty()) {
    retire();
    refusal = err;
    unavailable = true;
    return false;
  }

  std::array<WorldProbeParamsGpu, 2> zeroParams{};
  std::memcpy(dummyWorldParamsBuffer->mappedData(), zeroParams.data(), sizeof(zeroParams));
  WorldProbeSlotGpu zeroSlot{};
  std::memcpy(dummyWorldSlotBuffer->mappedData(), &zeroSlot, sizeof(zeroSlot));

  injectPipeline = std::move(injPipe.value());
  integratePipeline = std::move(intPipe.value());
  composePipeline = std::move(cmpPipe.value());
  depthSampler = std::move(smp.value());
  return true;
}

VolumetricFogRenderInput VolumetricFogResources::prepareFrame(
    const ViewVolumetricFogSettings& settings, const ViewCameraState& unjitteredCamera, rhi::Extent2D viewportExtent,
    bool hasShadowMap, bool hasLocalShadow, bool hasWorldProbe, bool blackSkyBackground,
    std::uint64_t sceneGeneration, std::uint64_t cameraIdentity, bool allowTemporal, bool hasBom) {
  const auto& P = unjitteredCamera.projection;
  const float rawNear = (std::abs(P[10]) > 1e-6f) ? (P[14] / P[10]) : 0.1f;
  const float camNear = (std::isfinite(rawNear) && rawNear > 0.0f) ? rawNear : 0.1f;
  const float zNear = std::clamp(camNear, 0.1f, 4.0f);
  const float zFar = std::max(std::clamp(settings.maxDistance, 8.0f, 256.0f), zNear + 1.0f);
  const float invLogRatio = 1.0f / std::log2(zFar / zNear);

  const std::uint32_t prevIndex = 1U - writeIndex;
  const bool canUseHistory = allowTemporal && historyValid && scatteringInitialized[prevIndex] &&
                             settings.temporalBlend > 0.0f && lastSceneGeneration == sceneGeneration &&
                             lastCameraIdentity == cameraIdentity &&
                             !isCameraCut(prevWorld, unjitteredCamera.worldMatrix);
  const float effectiveTemporal = allowTemporal ? std::clamp(settings.temporalBlend, 0.0f, 0.95f) : 0.0f;

  std::uint32_t flags = 0U;
  if (hasShadowMap) flags |= kVolFogFlagHasShadowMap;
  if (hasLocalShadow) flags |= kVolFogFlagHasLocalShadow;
  if (hasWorldProbe) flags |= kVolFogFlagHasWorldProbe;
  if (canUseHistory) flags |= kVolFogFlagHistoryValid;
  if (blackSkyBackground) flags |= kVolFogFlagBlackSky;
  if (hasBom) flags |= kVolFogFlagHasBom;

  VolumetricFogParamsGpu gpu{};
  gpu.prevViewProj = canUseHistory ? prevViewProj : multiply4x4(P, unjitteredCamera.view);
  gpu.currView = unjitteredCamera.view;
  gpu.projParams = {
      (std::abs(P[0]) > 1e-6f) ? (1.0f / P[0]) : 1.0f,
      (std::abs(P[5]) > 1e-6f) ? (1.0f / P[5]) : 1.0f,
      zNear,
      invLogRatio,
  };
  gpu.camPosAndMaxDist = {unjitteredCamera.worldPosition[0], unjitteredCamera.worldPosition[1],
                          unjitteredCamera.worldPosition[2], zFar};
  gpu.gridAndFrame = {grid.x, grid.y, grid.z, frameIndex};
  gpu.flagsAndSlots = {flags, 0U, 0U, 0U};
  gpu.albedoAndDensity = {
      std::clamp(settings.albedoRgb[0], 0.0f, 1.0f),
      std::clamp(settings.albedoRgb[1], 0.0f, 1.0f),
      std::clamp(settings.albedoRgb[2], 0.0f, 1.0f),
      std::max(settings.density, 0.0f) * std::clamp(settings.extinctionScale, 0.1f, 4.0f),
  };
  gpu.heightAndPhase = {
      settings.heightBase,
      std::max(settings.heightFalloff, 0.0f),
      std::clamp(settings.anisotropy, -0.9f, 0.9f),
      std::max(settings.giContribution, 0.0f),
  };
  gpu.scalesAndTemporal = {
      std::max(settings.sunScatteringScale, 0.0f),
      std::max(settings.localLightScatteringScale, 0.0f),
      effectiveTemporal,
      std::clamp(settings.affectSky, 0.0f, 1.0f),
  };
  gpu.ambientEmissionAndPad = {
      std::max(settings.ambientEmissionRgb[0], 0.0f),
      std::max(settings.ambientEmissionRgb[1], 0.0f),
      std::max(settings.ambientEmissionRgb[2], 0.0f),
      0.0f,
  };
  std::memcpy(paramsBuffer->mappedData(), &gpu, sizeof(gpu));

  VolumetricFogComposePush push{};
  push.gridAndFrame = {grid.x, grid.y, grid.z, frameIndex};
  push.depthParams = {zNear, invLogRatio, P[10], P[14]};
  push.screenAndSky = {
      1.0f / static_cast<float>(std::max(viewportExtent.width, 1U)),
      1.0f / static_cast<float>(std::max(viewportExtent.height, 1U)),
      std::clamp(settings.affectSky, 0.0f, 1.0f),
      effectiveTemporal > 0.0f ? 0.35f : 0.0f,
  };
  push.flagsAndPad = {flags, 0U, 0U, 0U};

  return VolumetricFogRenderInput{
      .injectPipeline = *injectPipeline,
      .integratePipeline = *integratePipeline,
      .composePipeline = *composePipeline,
      .depthSampler = *depthSampler,
      .paramsBuffer = *paramsBuffer,
      .dummyWorldParamsBuffer = *dummyWorldParamsBuffer,
      .dummyWorldSlotBuffer = *dummyWorldSlotBuffer,
      .prevScatteringBuffer = *scatteringBuffers[prevIndex],
      .currScatteringBuffer = *scatteringBuffers[writeIndex],
      .integratedBuffer = *integratedBuffer,
      .prevIncoming = scatteringInitialized[prevIndex] ? rhi::ResourceState::ComputeShaderRead
                                                       : rhi::ResourceState::Undefined,
      .currIncoming = scatteringInitialized[writeIndex] ? rhi::ResourceState::ComputeShaderRead
                                                        : rhi::ResourceState::Undefined,
      .integratedIncoming = integratedInitialized ? rhi::ResourceState::FragmentStorageRead
                                                  : rhi::ResourceState::Undefined,
      .gridX = grid.x,
      .gridY = grid.y,
      .gridZ = grid.z,
      .composePush = push,
  };
}

void VolumetricFogResources::commitFrame(const ViewCameraState& unjitteredCamera, std::uint64_t sceneGeneration,
                                         std::uint64_t cameraIdentity) noexcept {
  scatteringInitialized[writeIndex] = true;
  integratedInitialized = true;
  writeIndex = 1U - writeIndex;
  ++frameIndex;
  prevViewProj = multiply4x4(unjitteredCamera.projection, unjitteredCamera.view);
  prevWorld = unjitteredCamera.worldMatrix;
  lastSceneGeneration = sceneGeneration;
  lastCameraIdentity = cameraIdentity;
  historyValid = true;
}

}  // namespace atlantis::renderer
