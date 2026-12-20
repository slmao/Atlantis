#include <atlantis/renderer/diffuse_gi.h>

#include <atlantis/log.h>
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

}  // namespace

std::uint64_t estimateProbeWorldBudgetBytes(rhi::Extent2D extent, const WorldProbeGridConfig& config) noexcept {
  const std::uint64_t hdrComposeBytes = std::uint64_t{extent.width} * extent.height * 8ULL;
  const std::uint64_t axisBytes = 16ULL * sizeof(RomaAxisGpu);
  const std::uint64_t rectBytes = std::uint64_t{config.maxSurfaceRects} * sizeof(CornellRectGpu);
  const std::uint64_t paramsBytes = sizeof(WorldProbeParamsGpu);
  return hdrComposeBytes + config.bomBytes() + config.romaBytes() + 2ULL * config.probeBufferBytes() + axisBytes +
         rectBytes + config.surfaceAtlasBytes() + paramsBytes;
}

bool ProbeWorldGiResources::prepare(rhi::Device& device, const RenderPipelineShaderSet& shaders, rhi::Extent2D extent,
                                    const WorldProbeGridConfig& cfg, bool withAo, std::uint64_t maxBudgetBytes) {
  retire();
  config = cfg;

  if (!device.computeCapabilities().supported) {
    refusal = "probe-world-unsupported";
    return false;
  }
  if (cfg.romaResolution != 64U && cfg.romaResolution != 96U && cfg.romaResolution != 128U) {
    refusal = "probe-world-config";
    return false;
  }

  const auto* rotatePath = shaders.findComputeArtifact("diffuse_gi/roma_rotate");
  const auto* updatePath = shaders.findComputeArtifact("diffuse_gi/world_probe_update");
  const auto* composeArt =
      shaders.findArtifact(withAo ? "deferred/world_probe_compose_ao" : "deferred/world_probe_compose");
  if (!rotatePath || !updatePath || !composeArt) {
    refusal = "probe-world-shader";
    return false;
  }

  const auto rotateWords = readSpirvWords(*rotatePath);
  const auto updateWords = readSpirvWords(*updatePath);
  const auto composeVertWords = readSpirvWords(composeArt->vertexSpirv);
  const auto composeFragWords = readSpirvWords(composeArt->fragmentSpirv);
  if (rotateWords.empty() || updateWords.empty() || composeVertWords.empty() || composeFragWords.empty()) {
    refusal = "probe-world-shader";
    return false;
  }

  const std::array<rhi::ComputeBindingDesc, 3> rotateBindings = {{
      {.binding = 0, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
  }};
  auto rotPipe = device.createComputePipeline({
      .computeShader = {.spirvWords = rotateWords.data(), .wordCount = rotateWords.size()},
      .bindings = rotateBindings,
      .pushConstantSizeBytes = sizeof(RomaRotatePush),
      .debugName = ATL_DEBUG_NAME("diffuse_gi_roma_rotate"),
  });

  const std::array<rhi::ComputeBindingDesc, 7> updateBindings = {{
      {.binding = 0, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 1, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 2, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 3, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 4, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 5, .type = rhi::ComputeDescriptorType::StorageBuffer},
      {.binding = 6, .type = rhi::ComputeDescriptorType::StorageBuffer},
  }};
  auto updPipe = device.createComputePipeline({
      .computeShader = {.spirvWords = updateWords.data(), .wordCount = updateWords.size()},
      .bindings = updateBindings,
      .pushConstantSizeBytes = 0,
      .debugName = ATL_DEBUG_NAME("diffuse_gi_world_probe_update"),
  });

  auto cmpPipe = device.createPipeline({
      .vertexShader = {.spirvWords = composeVertWords.data(), .wordCount = composeVertWords.size()},
      .fragmentShader = {.spirvWords = composeFragWords.data(), .wordCount = composeFragWords.size()},
      .vertexInputLayout = {.strideBytes = 2 * sizeof(float),
                            .attributes = {{.location = 0, .offsetBytes = 0, .format = rhi::VertexAttributeFormat::Float2}}},
      .colorFormat = rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(WorldProbeComposePush),
      .sampledTextureBindingCount = withAo ? 7U : 6U,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .fragmentStorageBufferCount = 2U,
      .debugName = ATL_DEBUG_NAME(withAo ? "deferred_world_probe_compose_ao" : "deferred_world_probe_compose"),
  });

  if (rotPipe.isErr() || updPipe.isErr() || cmpPipe.isErr()) {
    refusal = "probe-world-pipeline";
    return false;
  }
  romaRotatePipeline = std::move(rotPipe.value());
  worldProbeUpdatePipeline = std::move(updPipe.value());
  compositionPipeline = std::move(cmpPipe.value());

  rhi::AllocationLimit budget{std::min(kDeferredGiBudget, maxBudgetBytes)};
  auto allocHdr = [&](std::unique_ptr<rhi::HdrColorTarget>& out, std::string_view name) -> std::string_view {
    (void)name;
    auto res = device.createHdrColorTarget({.extent = extent, .debugName = ATL_DEBUG_NAME(name), .allocation = &budget});
    if (res.isErr()) {
      return res.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "probe-world-budget"
                                                                           : "probe-world-allocation";
    }
    budget.maxBytes -= budget.committedBytes;
    bytes += budget.committedBytes;
    out = std::move(res.value());
    return {};
  };

  auto allocBuf = [&](std::unique_ptr<rhi::Buffer>& out, rhi::BufferPurpose purpose, rhi::BufferMemoryUsage mem,
                      std::size_t sizeBytes, std::string_view name) -> std::string_view {
    (void)name;
    auto res = device.createBuffer({.purpose = purpose,
                                    .sizeBytes = std::max<std::size_t>(sizeBytes, 16U),
                                    .memoryUsage = mem,
                                    .debugName = ATL_DEBUG_NAME(name),
                                    .allocation = &budget});
    if (res.isErr()) {
      return res.error() == rhi::BufferCreateError::BudgetExceeded ? "probe-world-budget" : "probe-world-allocation";
    }
    budget.maxBytes -= budget.committedBytes;
    bytes += budget.committedBytes;
    out = std::move(res.value());
    return {};
  };

  std::string_view err = allocHdr(composition, "probe_world_composition");
  if (err.empty()) {
    err = allocBuf(bomBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal, cfg.bomBytes(),
                   "probe_world_bom");
  }
  if (err.empty()) {
    err = allocBuf(romaBuffer, rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                   cfg.romaBytes(), "probe_world_roma");
  }
  if (err.empty()) {
    err = allocBuf(probeBuffers[0], rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                   cfg.probeBufferBytes(), "probe_world_slots_0");
  }
  if (err.empty()) {
    err = allocBuf(probeBuffers[1], rhi::BufferPurpose::StorageReadWrite, rhi::BufferMemoryUsage::DeviceLocal,
                   cfg.probeBufferBytes(), "probe_world_slots_1");
  }
  if (err.empty()) {
    err = allocBuf(axisBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   16U * sizeof(RomaAxisGpu), "probe_world_axes");
  }
  if (err.empty()) {
    err = allocBuf(surfaceRectBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   std::size_t{cfg.maxSurfaceRects} * sizeof(CornellRectGpu), "probe_world_rects");
  }
  if (err.empty()) {
    err = allocBuf(surfaceAtlasBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   cfg.surfaceAtlasBytes(), "probe_world_surface_atlas");
  }
  if (err.empty()) {
    err = allocBuf(paramsBuffer, rhi::BufferPurpose::Storage, rhi::BufferMemoryUsage::HostVisible,
                   sizeof(WorldProbeParamsGpu), "probe_world_params");
  }

  if (!err.empty()) {
    retire();
    refusal = err;
    return false;
  }

  // Zero host-visible metadata and initialize inactive probe buffers on GPU so even before a scene uploads
  // geometry, ProbeWorld runs cleanly with ww == 0 and preserves Dbase under Fatal VVL.
  std::memset(axisBuffer->mappedData(), 0, axisBuffer->sizeBytes());
  std::memset(surfaceRectBuffer->mappedData(), 0, surfaceRectBuffer->sizeBytes());
  std::memset(surfaceAtlasBuffer->mappedData(), 0, surfaceAtlasBuffer->sizeBytes());
  WorldProbeParamsGpu zeroParams{};
  zeroParams.gridOriginAndSpacing = {cfg.gridOrigin[0], cfg.gridOrigin[1], cfg.gridOrigin[2], cfg.spacing};
  zeroParams.gridDimsAndTotal = {cfg.gridDims[0], cfg.gridDims[1], cfg.gridDims[2], cfg.totalSlots()};
  zeroParams.volumeCenterAndHalf = {cfg.volumeCenter[0], cfg.volumeCenter[1], cfg.volumeCenter[2],
                                    cfg.volumeHalfExtent};
  zeroParams.romaInfo = {cfg.romaResolution, cfg.wordsPerColumn(), 0U, cfg.surfaceAtlasRes};
  zeroParams.probeTuning = {cfg.dMax, cfg.momentExponent, cfg.chebyshevGamma, cfg.varianceFloor};
  zeroParams.biasAndTemporal = {cfg.normalBias, cfg.viewBias, 0.0f, -1.0f};
  zeroParams.frameState = {0U, lightingVersion, 1U, 0U};
  writeParams(zeroParams);

  auto cmd = device.createCommandList();
  if (cmd.isErr()) {
    retire();
    refusal = "probe-world-init-cmd";
    return false;
  }
  render_graph::RenderGraphBuilder g;
  const auto rBom = g.declareResource("init_bom");
  const auto rP0 = g.declareResource("init_probe0");
  const auto rP1 = g.declareResource("init_probe1");
  const auto pClear = g.declarePass("probe_world_clear");
  g.writes(pClear, rBom, rhi::ResourceState::TransferDestination);
  g.writes(pClear, rP0, rhi::ResourceState::TransferDestination);
  g.writes(pClear, rP1, rhi::ResourceState::TransferDestination);
  g.setExecute(pClear, [&](rhi::CommandList& c) {
    c.fillBuffer(*bomBuffer, 0, bomBuffer->sizeBytes(), 0U);
    c.fillBuffer(*probeBuffers[0], 0, probeBuffers[0]->sizeBytes(), 0U);
    c.fillBuffer(*probeBuffers[1], 0, probeBuffers[1]->sizeBytes(), 0U);
  });
  const auto compiled = g.compile();
  if (compiled.isErr()) {
    retire();
    refusal = "probe-world-init-graph";
    return false;
  }
  const std::vector<render_graph::ResourceBinding> bindings = {
      {.resource = compiled.value().resourceAt(0),
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = bomBuffer.get()},
      {.resource = compiled.value().resourceAt(1),
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = probeBuffers[0].get()},
      {.resource = compiled.value().resourceAt(2),
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = probeBuffers[1].get()},
  };
  render_graph::execute(compiled.value(), bindings, *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) {
    retire();
    refusal = "probe-world-init-submit";
    return false;
  }
  bomUploaded = true;
  probeInitialized = {true, true};
  dirtyAxisMask = 0xFFFFU;
  return true;
}

bool ProbeWorldGiResources::uploadInitialState(rhi::Device& device, std::span<const std::uint32_t> bomWords,
                                               std::span<const RomaAxisGpu> axes,
                                               std::span<const CornellRectGpu> surfaceRects,
                                               std::span<const std::uint16_t> packedRgba16fAtlas,
                                               std::span<const WorldProbeSlotGpu> initialSlots) {
  if (!ready()) return false;
  if (bomWords.size() * sizeof(std::uint32_t) > bomBuffer->sizeBytes() ||
      axes.size() * sizeof(RomaAxisGpu) > axisBuffer->sizeBytes() ||
      surfaceRects.size() * sizeof(CornellRectGpu) > surfaceRectBuffer->sizeBytes() ||
      packedRgba16fAtlas.size() * sizeof(std::uint16_t) > surfaceAtlasBuffer->sizeBytes() ||
      initialSlots.size() * sizeof(WorldProbeSlotGpu) > probeBuffers[0]->sizeBytes()) {
    return false;
  }

  std::memcpy(axisBuffer->mappedData(), axes.data(), axes.size() * sizeof(RomaAxisGpu));
  if (!surfaceRects.empty()) {
    std::memcpy(surfaceRectBuffer->mappedData(), surfaceRects.data(), surfaceRects.size() * sizeof(CornellRectGpu));
  }
  if (!packedRgba16fAtlas.empty()) {
    std::memcpy(surfaceAtlasBuffer->mappedData(), packedRgba16fAtlas.data(),
                packedRgba16fAtlas.size() * sizeof(std::uint16_t));
  }

  const std::size_t bomBytes = bomWords.size() * sizeof(std::uint32_t);
  const std::size_t slotsBytes = initialSlots.size() * sizeof(WorldProbeSlotGpu);
  auto stagingBom = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = bomBytes});
  auto stagingSlots = device.createBuffer({.purpose = rhi::BufferPurpose::Staging, .sizeBytes = slotsBytes});
  auto cmd = device.createCommandList();
  if (stagingBom.isErr() || stagingSlots.isErr() || cmd.isErr()) return false;

  std::memcpy(stagingBom.value()->mappedData(), bomWords.data(), bomBytes);
  std::memcpy(stagingSlots.value()->mappedData(), initialSlots.data(), slotsBytes);

  render_graph::RenderGraphBuilder g;
  const auto rBom = g.declareResource("upload_bom");
  const auto rP0 = g.declareResource("upload_probe0");
  const auto rP1 = g.declareResource("upload_probe1");
  const auto pCopy = g.declarePass("probe_world_upload");
  g.writes(pCopy, rBom, rhi::ResourceState::TransferDestination);
  g.writes(pCopy, rP0, rhi::ResourceState::TransferDestination);
  g.writes(pCopy, rP1, rhi::ResourceState::TransferDestination);
  g.setExecute(pCopy, [&](rhi::CommandList& c) {
    c.copyBuffer(*stagingBom.value(), *bomBuffer, bomBytes);
    c.copyBuffer(*stagingSlots.value(), *probeBuffers[0], slotsBytes);
    c.copyBuffer(*stagingSlots.value(), *probeBuffers[1], slotsBytes);
  });
  const auto compiled = g.compile();
  if (compiled.isErr()) return false;
  const std::vector<render_graph::ResourceBinding> bindings = {
      {.resource = compiled.value().resourceAt(0),
       .incomingState = bomUploaded ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = bomBuffer.get()},
      {.resource = compiled.value().resourceAt(1),
       .incomingState = probeInitialized[0] ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = probeBuffers[0].get()},
      {.resource = compiled.value().resourceAt(2),
       .incomingState = probeInitialized[1] ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
       .finalState = rhi::ResourceState::ComputeShaderRead,
       .buffer = probeBuffers[1].get()},
  };
  render_graph::execute(compiled.value(), bindings, *cmd.value());
  if (device.submitCompute(std::move(cmd.value())).isErr() || device.waitIdle().isErr()) return false;

  bomUploaded = true;
  probeInitialized = {true, true};
  romaInitialized = false;
  dirtyAxisMask = 0xFFFFU;
  next = 0;
  frameIndex = 0;
  return true;
}

void ProbeWorldGiResources::writeParams(const WorldProbeParamsGpu& params) noexcept {
  if (paramsBuffer && paramsBuffer->mappedData() != nullptr) {
    std::memcpy(paramsBuffer->mappedData(), &params, sizeof(params));
  }
}

DeferredProbeWorldGiInput ProbeWorldGiResources::makeFrameInput(const WorldProbeComposePush& composePush) noexcept {
  const std::uint32_t curr = next;
  const std::uint32_t prev = 1U - curr;
  return DeferredProbeWorldGiInput{
      .romaRotatePipeline = dirtyAxisMask != 0U ? romaRotatePipeline.get() : nullptr,
      .worldProbeUpdatePipeline = *worldProbeUpdatePipeline,
      .compositionPipeline = *compositionPipeline,
      .bomBuffer = *bomBuffer,
      .axisBuffer = *axisBuffer,
      .romaBuffer = *romaBuffer,
      .surfaceRectBuffer = *surfaceRectBuffer,
      .surfaceAtlasBuffer = *surfaceAtlasBuffer,
      .paramsBuffer = *paramsBuffer,
      .prevProbeBuffer = *probeBuffers[prev],
      .currProbeBuffer = *probeBuffers[curr],
      .composition = *composition,
      .bomIncoming = rhi::ResourceState::ComputeShaderRead,
      .romaIncoming = romaInitialized ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
      .prevProbeIncoming = probeInitialized[prev] ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
      .currProbeIncoming = probeInitialized[curr] ? rhi::ResourceState::ComputeShaderRead : rhi::ResourceState::Undefined,
      .rotatePush = RomaRotatePush{config.romaResolution, config.wordsPerColumn(), dirtyAxisMask, 1U},
      .probeSlotCount = config.totalSlots(),
      .composePush = composePush,
  };
}

void ProbeWorldGiResources::advanceFrame() noexcept {
  if (dirtyAxisMask != 0U) {
    romaInitialized = true;
    dirtyAxisMask = 0U;
  }
  probeInitialized[next] = true;
  next = 1U - next;
  ++frameIndex;
}

}  // namespace atlantis::renderer
