#include <atlantis/renderer/diffuse_gi.h>

#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/scene_render_pipeline.h>

#include <algorithm>
#include <array>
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

}  // namespace

std::uint64_t estimateSpecularGiBudgetBytes(rhi::Extent2D extent, std::uint32_t resolutionDivisor) noexcept {
  const std::uint64_t div = resolutionDivisor >= 4U ? 4ULL : 2ULL;
  const std::uint64_t w = std::max<std::uint64_t>(extent.width, 1ULL);
  const std::uint64_t h = std::max<std::uint64_t>(extent.height, 1ULL);
  const std::uint64_t hw = (w + div - 1ULL) / div;
  const std::uint64_t hh = (h + div - 1ULL) / div;
  const std::uint64_t halfSsboBytes = hw * hh * 8ULL;                    // uint2 RGB9E5 + meta
  const std::uint64_t halfVarBytes = ((hw + 1ULL) / 2ULL) * hh * 4ULL;   // pair-packed fp16 Welford variance
  const std::uint64_t composeTargetBytes = w * h * 8ULL;                 // RGBA16F full-res HDR
  const std::uint64_t smallBytes = sizeof(SpecularGiParamsGpu) + 2ULL * sizeof(WorldProbeParamsGpu) +
                                   16ULL * sizeof(RomaAxisGpu) + sizeof(WorldProbeSlotGpu) + 64ULL;
  return 3ULL * halfSsboBytes + 2ULL * halfVarBytes + composeTargetBytes + smallBytes;
}

bool SpecularGiResources::prepare(rhi::Device& device, const RenderPipelineShaderSet& shaders, rhi::Extent2D ext,
                                  std::uint64_t maxBudgetBytes, bool isolated, std::uint32_t divisor) {
  retire();
  if (ext.width == 0U || ext.height == 0U) {
    refusal = "specular-gi-extent";
    return false;
  }
  extent = ext;
  resolutionDivisor = divisor >= 4U ? 4U : 2U;
  halfExtent = {(ext.width + resolutionDivisor - 1U) / resolutionDivisor,
                (ext.height + resolutionDivisor - 1U) / resolutionDivisor};

  const auto caps = device.computeCapabilities();
  if (!caps.supported || caps.maxPerStageDescriptorStorageBuffers < 13U ||
      caps.maxPerStageDescriptorSampledImages < 6U) {
    refusal = "specular-gi-unsupported";
    return false;
  }

  const auto* tracePath = shaders.findComputeArtifact("diffuse_gi/specular_gi_trace");
  const auto* filterPath = shaders.findComputeArtifact("diffuse_gi/specular_gi_filter");
  const auto* composeArt = shaders.findArtifact("deferred/specular_gi_compose");
  if (!tracePath || !filterPath || !composeArt) {
    refusal = "specular-gi-shader";
    return false;
  }

  const auto traceWords = readSpirvWords(*tracePath);
  const auto filterWords = readSpirvWords(*filterPath);
  const auto composeVertWords = readSpirvWords(composeArt->vertexSpirv);
  const auto composeFragWords = readSpirvWords(composeArt->fragmentSpirv);
  if (traceWords.empty() || filterWords.empty() || composeVertWords.empty() || composeFragWords.empty()) {
    refusal = "specular-gi-shader";
    return false;
  }

  const std::array<rhi::ComputeBindingDesc, 19> traceBindings = {{
      {.binding = 0, .type = rhi::ComputeDescriptorType::SampledTexture},
      {.binding = 1, .type = rhi::ComputeDescriptorType::SampledTexture},
      {.binding = 2, .type = rhi::ComputeDescriptorType::SampledTexture},
      {.binding = 3, .type = rhi::ComputeDescriptorType::SampledTexture},
      {.binding = 4, .type = rhi::ComputeDescriptorType::SampledTexture},
      {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 7, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 8, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 9, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 10, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 11, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 12, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 13, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 14, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 15, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 16, .type = rhi::ComputeDescriptorType::SampledTexture},
      {.binding = 17, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 18, .type = rhi::ComputeDescriptorType::StorageBuffer},
  }};
  auto trPipe = device.createComputePipeline({
      .computeShader = {.spirvWords = traceWords.data(), .wordCount = traceWords.size()},
      .bindings = traceBindings,
      .pushConstantSizeBytes = 0,
      .debugName = ATL_DEBUG_NAME("diffuse_gi_specular_gi_trace"),
  });

  const std::array<rhi::ComputeBindingDesc, 7> filterBindings = {{
      {.binding = 0, .type = rhi::ComputeDescriptorType::SampledTexture},
      {.binding = 1, .type = rhi::ComputeDescriptorType::SampledTexture},
      {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
  }};
  auto fltPipe = device.createComputePipeline({
      .computeShader = {.spirvWords = filterWords.data(), .wordCount = filterWords.size()},
      .bindings = filterBindings,
      .pushConstantSizeBytes = sizeof(SpecularFilterPush),
      .debugName = ATL_DEBUG_NAME("diffuse_gi_specular_gi_filter"),
  });

  auto cmpPipe = device.createPipeline({
      .vertexShader = {.spirvWords = composeVertWords.data(), .wordCount = composeVertWords.size()},
      .fragmentShader = {.spirvWords = composeFragWords.data(), .wordCount = composeFragWords.size()},
      .vertexInputLayout = {.strideBytes = 2 * sizeof(float),
                            .attributes = {{.location = 0, .offsetBytes = 0, .format = rhi::VertexAttributeFormat::Float2}}},
      .colorFormat = rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(SpecularComposePush),
      .sampledTextureBindingCount = 8U,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .isolatedBindingsOnly = isolated,
      .fragmentStorageBufferCount = 1U,
      .debugName = ATL_DEBUG_NAME("deferred_specular_gi_compose"),
  });

  if (trPipe.isErr() || fltPipe.isErr() || cmpPipe.isErr()) {
    refusal = "specular-gi-pipeline";
    return false;
  }
  tracePipeline = std::move(trPipe.value());
  filterPipeline = std::move(fltPipe.value());
  composePipeline = std::move(cmpPipe.value());

  rhi::AllocationLimit budget{std::min(kDeferredSpecularGiBudget, maxBudgetBytes)};
  auto allocBuf = [&](std::unique_ptr<rhi::Buffer>& out, rhi::BufferPurpose purpose, rhi::BufferMemoryUsage mem,
                      std::size_t sizeBytes, std::string_view name) -> std::string_view {
    (void)name;
    auto res = device.createBuffer({.purpose = purpose,
                                    .sizeBytes = std::max<std::size_t>(sizeBytes, 16U),
                                    .memoryUsage = mem,
                                    .debugName = ATL_DEBUG_NAME(name),
                                    .allocation = &budget});
    if (res.isErr()) {
      return res.error() == rhi::BufferCreateError::BudgetExceeded ? "specular-gi-budget" : "specular-gi-allocation";
    }
    budget.maxBytes -= budget.committedBytes;
    bytes += budget.committedBytes;
    out = std::move(res.value());
    return {};
  };

  const std::size_t halfSsboBytes = std::size_t{halfExtent.width} * halfExtent.height * 8U;
  const std::size_t halfVarBytes = std::size_t{(halfExtent.width + 1U) / 2U} * halfExtent.height * 4U;
  std::string_view err = allocBuf(historyBuffers[0], rhi::BufferPurpose::StorageReadWrite,
                                  rhi::BufferMemoryUsage::DeviceLocal, halfSsboBytes, "specular_gi_history_0");
  if (err.empty()) {
    err = allocBuf(historyBuffers[1], rhi::BufferPurpose::StorageReadWrite,
                   rhi::BufferMemoryUsage::DeviceLocal, halfSsboBytes, "specular_gi_history_1");
  }
  if (err.empty()) {
    err = allocBuf(varianceBuffers[0], rhi::BufferPurpose::StorageReadWrite,
                   rhi::BufferMemoryUsage::DeviceLocal, halfVarBytes, "specular_gi_variance_0");
  }
  if (err.empty()) {
    err = allocBuf(varianceBuffers[1], rhi::BufferPurpose::StorageReadWrite,
                   rhi::BufferMemoryUsage::DeviceLocal, halfVarBytes, "specular_gi_variance_1");
  }
  if (err.empty()) {
    err = allocBuf(filteredBuffer, rhi::BufferPurpose::StorageReadWrite,
                   rhi::BufferMemoryUsage::DeviceLocal, halfSsboBytes, "specular_gi_filtered");
  }
  if (err.empty()) {
    err = allocBuf(paramsBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   sizeof(SpecularGiParamsGpu), "specular_gi_params");
  }
  if (err.empty()) {
    err = allocBuf(dummyWorldParamsBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   2U * sizeof(WorldProbeParamsGpu), "specular_gi_dummy_world_params");
  }
  if (err.empty()) {
    err = allocBuf(dummyAxisBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   16U * sizeof(RomaAxisGpu), "specular_gi_dummy_axes");
  }
  if (err.empty()) {
    err = allocBuf(dummyUintBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   64U, "specular_gi_dummy_uint");
  }
  if (err.empty()) {
    err = allocBuf(dummySlotBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   sizeof(WorldProbeSlotGpu), "specular_gi_dummy_slot");
  }
  if (err.empty()) {
    auto compRes = device.createHdrColorTarget(
        {.extent = extent, .debugName = ATL_DEBUG_NAME("specular_gi_composition"), .allocation = &budget});
    if (compRes.isErr()) {
      err = compRes.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "specular-gi-budget"
                                                                               : "specular-gi-allocation";
    } else {
      budget.maxBytes -= budget.committedBytes;
      bytes += budget.committedBytes;
      composition = std::move(compRes.value());
    }
  }
  if (err.empty()) {
    auto cube = device.createSampledTexture({.extent = {1, 1},
                                             .format = rhi::SampledTextureFormat::Rgba8Unorm,
                                             .dimension = rhi::SampledTextureDimension::TextureCube,
                                             .mipLevelCount = 1,
                                             .debugName = ATL_DEBUG_NAME("specular_gi_black_cube")});
    auto cubeSmp = device.createSampler({.filter = rhi::Filter::Linear,
                                         .addressMode = rhi::AddressMode::ClampToEdge,
                                         .debugName = ATL_DEBUG_NAME("specular_gi_black_cube_sampler")});
    auto linSmp = device.createSampler({.filter = rhi::Filter::Linear,
                                        .addressMode = rhi::AddressMode::ClampToEdge,
                                        .debugName = ATL_DEBUG_NAME("specular_gi_linear_sampler")});
    if (cube.isErr() || cubeSmp.isErr() || linSmp.isErr()) {
      err = "specular-gi-allocation";
    } else {
      fallbackBlackCube = std::move(cube.value());
      fallbackCubeSampler = std::move(cubeSmp.value());
      linearSampler = std::move(linSmp.value());
    }
  }

  if (!err.empty()) {
    retire();
    refusal = err;
    return false;
  }

  std::memset(dummyWorldParamsBuffer->mappedData(), 0, dummyWorldParamsBuffer->sizeBytes());
  std::memset(dummyAxisBuffer->mappedData(), 0, dummyAxisBuffer->sizeBytes());
  std::memset(dummyUintBuffer->mappedData(), 0, dummyUintBuffer->sizeBytes());
  std::memset(dummySlotBuffer->mappedData(), 0, dummySlotBuffer->sizeBytes());
  SpecularGiParamsGpu zeroParams{};
  zeroParams.viewRow0AndExposure = {1.0f, 0.0f, 0.0f, 1.0f};
  zeroParams.viewRow1AndMaxRough = {0.0f, 1.0f, 0.0f, maxRoughness};
  zeroParams.viewRow2AndOverride = {0.0f, 0.0f, 1.0f, -1.0f};
  zeroParams.extentAndHalf = {extent.width, extent.height, halfExtent.width, halfExtent.height};
  zeroParams.frameAndFlags = {0U, lightingVersion, 0U, maxSsrSteps};
  zeroParams.tuningAndProjOffY = {24.0f, 0.08f, 0.0f, 12.0f};
  writeParams(zeroParams);

  auto cmd = device.createCommandList();
  auto cubeStaging = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = 24U});
  if (cmd.isErr() || cubeStaging.isErr()) {
    retire();
    refusal = "specular-gi-init-cmd";
    return false;
  }
  std::memset(cubeStaging.value()->mappedData(), 0, 24U);

  render_graph::RenderGraphBuilder g;
  const auto rH0 = g.declareResource("spec_init_h0");
  const auto rH1 = g.declareResource("spec_init_h1");
  const auto rV0 = g.declareResource("spec_init_v0");
  const auto rV1 = g.declareResource("spec_init_v1");
  const auto rFlt = g.declareResource("spec_init_flt");
  const auto rCube = g.declareResource("spec_init_cube");
  const auto pClear = g.declarePass("specular_gi_clear");
  g.writes(pClear, rH0, rhi::ResourceState::TransferDestination);
  g.writes(pClear, rH1, rhi::ResourceState::TransferDestination);
  g.writes(pClear, rV0, rhi::ResourceState::TransferDestination);
  g.writes(pClear, rV1, rhi::ResourceState::TransferDestination);
  g.writes(pClear, rFlt, rhi::ResourceState::TransferDestination);
  g.writes(pClear, rCube, rhi::ResourceState::TransferDestination);
  g.setExecute(pClear, [&](rhi::CommandList& c) {
    c.fillBuffer(*historyBuffers[0], 0, historyBuffers[0]->sizeBytes(), 0U);
    c.fillBuffer(*historyBuffers[1], 0, historyBuffers[1]->sizeBytes(), 0U);
    c.fillBuffer(*varianceBuffers[0], 0, varianceBuffers[0]->sizeBytes(), 0U);
    c.fillBuffer(*varianceBuffers[1], 0, varianceBuffers[1]->sizeBytes(), 0U);
    c.fillBuffer(*filteredBuffer, 0, filteredBuffer->sizeBytes(), 0U);
    std::array<rhi::SampledTextureUploadRegion, 6> regions{};
    for (std::uint32_t layer = 0; layer < 6U; ++layer) {
      regions[layer] = {.bufferOffsetBytes = std::size_t{layer} * 4U,
                        .mipLevel = 0,
                        .arrayLayer = layer,
                        .extent = {1, 1}};
    }
    c.copyBufferToTexture(*cubeStaging.value(), *fallbackBlackCube, regions);
  });
  const auto compiled = g.compile();
  if (compiled.isErr()) {
    retire();
    refusal = "specular-gi-init-graph";
    return false;
  }
  std::vector<render_graph::ResourceBinding> bindings{
      {.resource = compiled.value().resourceAt(0),
       .incomingState = rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = historyBuffers[0].get()},
      {.resource = compiled.value().resourceAt(1),
       .incomingState = rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = historyBuffers[1].get()},
      {.resource = compiled.value().resourceAt(2),
       .incomingState = rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = varianceBuffers[0].get()},
      {.resource = compiled.value().resourceAt(3),
       .incomingState = rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = varianceBuffers[1].get()},
      {.resource = compiled.value().resourceAt(4),
       .incomingState = rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = filteredBuffer.get()},
      {.resource = compiled.value().resourceAt(5),
       .sampledTexture = fallbackBlackCube.get(),
       .incomingState = rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ShaderRead},
  };
  render_graph::execute(compiled.value(), bindings, *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) {
    retire();
    refusal = "specular-gi-init-submit";
    return false;
  }
  historyInitialized = {true, true};
  varianceInitialized = {true, true};
  filteredInitialized = true;
  resetHistoryPending = true;
  return true;
}

void SpecularGiResources::writeParams(const SpecularGiParamsGpu& params) noexcept {
  if (paramsBuffer && paramsBuffer->mappedData() != nullptr) {
    std::memcpy(paramsBuffer->mappedData(), &params, sizeof(params));
  }
}

void SpecularGiResources::applyLightingChange(DiffuseGiLightingChange change) noexcept {
  if (change == DiffuseGiLightingChange::Step) {
    ++lightingVersion;
    if (lightingVersion == 0U) lightingVersion = 1U;
    resetHistoryPending = true;
    dynamicLightingFramesLeft = 0U;
  } else if (change == DiffuseGiLightingChange::Continuous) {
    pulseDynamicLighting(6U);
  }
}

SpecularGiParamsGpu SpecularGiResources::makeParams(const std::array<float, 16>& view,
                                                    const std::array<float, 16>& proj,
                                                    const std::array<float, 16>& prevClipFromCurrView,
                                                    const std::array<float, 3>& camWorldPos, float exposureScale,
                                                    bool hasSurfaceCache, bool hasFarCascade, bool hasSkyEnv,
                                                    bool historyValid, bool colorHistoryValid,
                                                    float constantOverride, bool hasMotionVectors) const noexcept {
  const bool effectiveHistory = historyValid && hasPreviousViewProj && !resetHistoryPending;
  const std::uint32_t flags = (hasSurfaceCache ? (1U << 0U) : 0U) |
                              (hasFarCascade ? (1U << 1U) : 0U) |
                              (hasSkyEnv ? (1U << 2U) : 0U) |
                              (effectiveHistory ? (1U << 3U) : 0U) |
                              (colorHistoryValid ? (1U << 4U) : 0U) |
                              (resetHistoryPending ? (1U << 5U) : 0U) |
                              (hasMotionVectors ? (1U << 6U) : 0U) |
                              (dynamicLightingFramesLeft > 0U ? (1U << 7U) : 0U) |
                              (resolutionDivisor >= 4U ? (1U << 8U) : 0U);
  return SpecularGiParamsGpu{
      .prevViewProj = hasPreviousViewProj ? previousViewProj : multiply4x4(proj, view),
      .prevClipFromCurrentView = prevClipFromCurrView,
      .viewRow0AndExposure = {view[0], view[4], view[8], std::max(exposureScale, 1e-3f)},
      .viewRow1AndMaxRough = {view[1], view[5], view[9], maxRoughness},
      .viewRow2AndOverride = {view[2], view[6], view[10], constantOverride},
      .projection = {1.0f / proj[0], 1.0f / proj[5], proj[10], proj[14]},
      .camPosAndProjOffX = {camWorldPos[0], camWorldPos[1], camWorldPos[2], proj[8]},
      .extentAndHalf = {extent.width, extent.height, halfExtent.width, halfExtent.height},
      .frameAndFlags = {frameIndex, lightingVersion, flags, maxSsrSteps},
      .tuningAndProjOffY = {24.0f, 0.08f, proj[9], 12.0f},
  };
}

SpecularComposePush SpecularGiResources::makeComposePush(const std::array<float, 16>& proj, bool hasEnv, bool hasAo,
                                                         bool blackSky, SpecularGiDebugMode debugMode) const noexcept {
  const std::uint32_t flags =
      (hasEnv ? 1U : 0U) | (hasAo ? 2U : 0U) | (blackSky ? 4U : 0U) | (resolutionDivisor >= 4U ? 8U : 0U);
  return SpecularComposePush{
      .extentAndHalf = {extent.width, extent.height, halfExtent.width, halfExtent.height},
      .projection = {1.0f / proj[0], 1.0f / proj[5], proj[10], proj[14]},
      .offsetAndMaxRough = {proj[8], proj[9], maxRoughness, 0.0f},
      .flagsAndDebug = {flags, static_cast<std::uint32_t>(debugMode), frameIndex, 0U},
  };
}

DeferredSpecularGiInput SpecularGiResources::makeFrameInput(const SpecularComposePush& composePush) noexcept {
  const std::uint32_t curr = next;
  const std::uint32_t prev = 1U - curr;
  lastComposePush = composePush;
  return DeferredSpecularGiInput{
      .tracePipeline = *tracePipeline,
      .filterPipeline = *filterPipeline,
      .composePipeline = *composePipeline,
      .paramsBuffer = *paramsBuffer,
      .prevSpecBuffer = historyBuffers[prev].get(),
      .currSpecBuffer = *historyBuffers[curr],
      .filteredSpecBuffer = *filteredBuffer,
      .prevVarianceBuffer = varianceBuffers[prev].get(),
      .currVarianceBuffer = *varianceBuffers[curr],
      .dummyWorldParamsBuffer = *dummyWorldParamsBuffer,
      .dummyAxisBuffer = *dummyAxisBuffer,
      .dummyUintBuffer = *dummyUintBuffer,
      .dummySlotBuffer = *dummySlotBuffer,
      .composition = *composition,
      .fallbackBlackCube = *fallbackBlackCube,
      .fallbackCubeSampler = *fallbackCubeSampler,
      .linearSampler = *linearSampler,
      .prevSpecIncoming = historyInitialized[prev] ? rhi::ResourceState::ComputeShaderRead
                                                   : rhi::ResourceState::Undefined,
      .currSpecIncoming = historyInitialized[curr] ? rhi::ResourceState::ComputeShaderRead
                                                   : rhi::ResourceState::Undefined,
      .filteredSpecIncoming = filteredInitialized ? rhi::ResourceState::ComputeShaderRead
                                                  : rhi::ResourceState::Undefined,
      .prevVarianceIncoming = varianceInitialized[prev] ? rhi::ResourceState::ComputeShaderRead
                                                        : rhi::ResourceState::Undefined,
      .currVarianceIncoming = varianceInitialized[curr] ? rhi::ResourceState::ComputeShaderRead
                                                        : rhi::ResourceState::Undefined,
      .halfExtent = halfExtent,
      .composePush = lastComposePush,
      .twoPassFilter = twoPassFilter,
  };
}

void SpecularGiResources::advanceFrame() noexcept {
  historyInitialized[next] = true;
  varianceInitialized[next] = true;
  filteredInitialized = true;
  resetHistoryPending = false;
  if (dynamicLightingFramesLeft > 0U) --dynamicLightingFramesLeft;
  next = 1U - next;
  ++frameIndex;
}

}  // namespace atlantis::renderer
