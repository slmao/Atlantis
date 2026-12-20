// Spec 0256 / ADR 0294: Fatal-VVL GPU verification of single-queue compute pipelines,
// DeviceLocal RW storage buffers, fragment RO SSBO binding 10, ping-pong history, and image sampling.

#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/rhi/types.h>
#include <atlantis/shader_system/shader_manifest.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>

#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

namespace {

using namespace atlantis::rhi;
using namespace atlantis::render_graph;

struct SmokePush {
  std::uint32_t count = 0;
  std::uint32_t addend = 0;
};

constexpr std::array<float, 6> kFullscreen = {-1.0f, -1.0f, 3.0f, -1.0f, -1.0f, 3.0f};
constexpr std::array<std::uint16_t, 3> kTriIndices = {0, 1, 2};

std::vector<std::uint32_t> loadSpirv(const std::filesystem::path& path) {
  std::ifstream file(path, std::ios::binary | std::ios::ate);
  REQUIRE(file.is_open());
  const auto bytes = file.tellg();
  REQUIRE(bytes > 0);
  REQUIRE(bytes % 4 == 0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4);
  file.seekg(0);
  file.read(reinterpret_cast<char*>(words.data()), bytes);
  REQUIRE(file.good());
  return words;
}

std::filesystem::path smokeComputeSpirvPath() {
  const std::filesystem::path manifestPath(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  auto manifest = atlantis::shader_system::loadShaderManifest(manifestPath.string());
  REQUIRE(manifest.isOk());
  const auto* entry = manifest.value().findCompute("compute/smoke_buffer_add");
  REQUIRE(entry != nullptr);
  return manifestPath.parent_path() / entry->computeSpirv;
}

}  // namespace

TEST_CASE("Spec 0256 GPU: compute capabilities and DeviceLocal AllocationLimit enforcement",
          "[vulkan][gpu][compute]") {
  auto device = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis compute caps test", .enableValidationLayers = true});
  REQUIRE(device.isOk());
  Device& gpu = *device.value();

  const ComputeCapabilities caps = gpu.computeCapabilities();
  CHECK(caps.supported);
  CHECK(caps.maxWorkGroupCount[0] >= 65535U);
  CHECK(caps.maxWorkGroupSize[0] >= 128U);
  CHECK(caps.maxWorkGroupInvocations >= 128U);
  CHECK(caps.maxComputeSharedMemorySize >= 16384U);
  CHECK(caps.maxStorageBufferRange >= 134217728U);
  CHECK(caps.maxPerStageDescriptorStorageBuffers >= 4U);
  CHECK(caps.maxPushConstantsSize >= 128U);

  AllocationLimit tinyBudget{.maxBytes = 128};
  auto over = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                .sizeBytes = 65536,
                                .memoryUsage = BufferMemoryUsage::DeviceLocal,
                                .allocation = &tinyBudget});
  REQUIRE(over.isErr());
  CHECK(over.error() == BufferCreateError::BudgetExceeded);
}

TEST_CASE("Spec 0256 GPU: upload -> CS1 -> CS2 (same pipeline) -> fragment binding 10 -> readback",
          "[vulkan][gpu][compute]") {
  auto device = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis compute-to-fragment test", .enableValidationLayers = true});
  REQUIRE(device.isOk());
  Device& gpu = *device.value();

  const auto compWords = loadSpirv(smokeComputeSpirvPath());
  const std::array<ComputeBindingDesc, 2> compBindings = {{
      {.binding = 0, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto compPipe = gpu.createComputePipeline({
      .computeShader = {.spirvWords = compWords.data(), .wordCount = compWords.size()},
      .bindings = compBindings,
      .pushConstantSizeBytes = sizeof(SmokePush),
      .debugName = "smoke_buffer_add",
  });
  REQUIRE(compPipe.isOk());

  const std::filesystem::path fixtureDir(ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR);
  const auto vertWords = loadSpirv(fixtureDir / "compute_frag_ssbo_read.vert.spv");
  const auto fragWords = loadSpirv(fixtureDir / "compute_frag_ssbo_read.frag.spv");
  auto drawPipe = gpu.createPipeline({
      .vertexShader = {.spirvWords = vertWords.data(), .wordCount = vertWords.size()},
      .fragmentShader = {.spirvWords = fragWords.data(), .wordCount = fragWords.size()},
      .vertexInputLayout = {.strideBytes = 2 * sizeof(float),
                            .attributes = {{.location = 0, .offsetBytes = 0, .format = VertexAttributeFormat::Float2}}},
      .colorFormat = Format::Rgba8Unorm,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .fragmentStorageBufferCount = 1,
      .debugName = "compute_frag_ssbo_read",
  });
  REQUIRE(drawPipe.isOk());

  constexpr std::size_t kCount = 4;
  constexpr std::size_t kBufBytes = kCount * sizeof(std::uint32_t);
  auto staging = gpu.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = kBufBytes});
  auto bufA = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                .sizeBytes = kBufBytes,
                                .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto bufB = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                .sizeBytes = kBufBytes,
                                .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto bufC = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                .sizeBytes = kBufBytes,
                                .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto verts = gpu.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(kFullscreen)});
  auto indices = gpu.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(kTriIndices)});
  REQUIRE((staging.isOk() && bufA.isOk() && bufB.isOk() && bufC.isOk() && verts.isOk() && indices.isOk()));
  CHECK(bufA.value()->mappedData() == nullptr);
  CHECK(bufA.value()->memoryUsage() == BufferMemoryUsage::DeviceLocal);

  const std::array<std::uint32_t, kCount> initial = {10U, 20U, 30U, 40U};
  std::memcpy(staging.value()->mappedData(), initial.data(), kBufBytes);
  std::memcpy(verts.value()->mappedData(), kFullscreen.data(), sizeof(kFullscreen));
  std::memcpy(indices.value()->mappedData(), kTriIndices.data(), sizeof(kTriIndices));

  constexpr Extent2D kExtent{8, 8};
  auto offscreen = gpu.createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());
  auto target = offscreen.value()->acquireTarget();
  REQUIRE(target.isOk());
  auto readback = gpu.createBuffer({.purpose = BufferPurpose::Readback,
                                    .sizeBytes = std::size_t{kExtent.width} * kExtent.height * 4});
  REQUIRE(readback.isOk());
  auto cmdList = gpu.createCommandList();
  REQUIRE(cmdList.isOk());

  // Upload -> CS1 (bufA + 5 -> bufB) -> CS2 (same pipeline: bufB + 7 -> bufC) -> FS reads bufC at binding 10.
  RenderGraphBuilder g;
  const auto rA = g.declareResource("bufA");
  const auto rB = g.declareResource("bufB");
  const auto rC = g.declareResource("bufC");
  const auto rColor = g.declareResource("color");

  const auto pUpload = g.declarePass("upload");
  g.writes(pUpload, rA, ResourceState::TransferDestination);
  g.setExecute(pUpload, [&](CommandList& cmd) { cmd.copyBuffer(*staging.value(), *bufA.value(), kBufBytes); });

  const auto pCs1 = g.declarePass("cs1");
  g.reads(pCs1, rA, ResourceState::ComputeShaderRead);
  g.writes(pCs1, rB, ResourceState::ComputeShaderWrite);
  g.setExecute(pCs1, [&](CommandList& cmd) {
    const SmokePush push{static_cast<std::uint32_t>(kCount), 5U};
    cmd.bindComputePipeline(*compPipe.value());
    cmd.bindComputeStorageBuffer(0, *bufA.value());
    cmd.bindComputeStorageBuffer(1, *bufB.value());
    cmd.pushComputeConstant(&push, sizeof(push));
    cmd.dispatch(1, 1, 1);
  });

  const auto pCs2 = g.declarePass("cs2");
  g.reads(pCs2, rB, ResourceState::ComputeShaderRead);
  g.writes(pCs2, rC, ResourceState::ComputeShaderWrite);
  g.setExecute(pCs2, [&](CommandList& cmd) {
    const SmokePush push{static_cast<std::uint32_t>(kCount), 7U};
    cmd.bindComputePipeline(*compPipe.value());
    cmd.bindComputeStorageBuffer(0, *bufB.value());
    cmd.bindComputeStorageBuffer(1, *bufC.value());
    cmd.pushComputeConstant(&push, sizeof(push));
    cmd.dispatch(1, 1, 1);
  });

  const auto pDraw = g.declarePass("fs_read");
  g.reads(pDraw, rC, ResourceState::FragmentStorageRead);
  g.writes(pDraw, rColor, ResourceState::ColorAttachmentOutput);
  g.setExecute(pDraw, [&](CommandList& cmd) {
    cmd.bindPipeline(*drawPipe.value());
    cmd.bindVertexBuffer(*verts.value());
    cmd.bindIndexBuffer(*indices.value());
    cmd.bindFragmentStorageBuffer(kFragmentStorageBufferBaseBinding, *bufC.value());
    cmd.drawIndexed(3);
  });

  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  const std::vector<ResourceBinding> bindings = {
      {.resource = compiled.value().resourceAt(0), .buffer = bufA.value().get()},
      {.resource = compiled.value().resourceAt(1), .buffer = bufB.value().get()},
      {.resource = compiled.value().resourceAt(2), .buffer = bufC.value().get()},
      {.resource = compiled.value().resourceAt(3),
       .target = target.value().get(),
       .finalState = ResourceState::TransferSource},
  };
  const auto endStates = execute(compiled.value(), bindings, *cmdList.value());

  RenderGraphBuilder copyGraph;
  const auto copyRes = copyGraph.declareResource("copy_src");
  const auto copyPass = copyGraph.declarePass("copy_rt");
  copyGraph.writes(copyPass, copyRes, ResourceState::TransferSource);
  copyGraph.setExecute(copyPass, [&](CommandList& cmd) { cmd.copyRenderTargetToBuffer(*target.value(), *readback.value()); });
  const auto compiledCopy = copyGraph.compile();
  REQUIRE(compiledCopy.isOk());
  execute(compiledCopy.value(),
          {{.resource = compiledCopy.value().resourceAt(0),
            .target = target.value().get(),
            .incomingState = endStates[3]}},
          *cmdList.value());

  REQUIRE(gpu.submit(std::move(cmdList.value()), *target.value()).isOk());
  REQUIRE(gpu.waitIdle().isOk());

  const auto* px = static_cast<const std::uint8_t*>(readback.value()->mappedData());
  REQUIRE(px != nullptr);
  // Expect (10+5+7, 20+5+7, 30+5+7, 255) = (22, 32, 42, 255).
  CHECK(px[0] == 22U);
  CHECK(px[1] == 32U);
  CHECK(px[2] == 42U);
  CHECK(px[3] == 255U);
}

TEST_CASE("Spec 0256 GPU: 4-frame ping-pong history via submitCompute, fillBuffer reset, and recreate",
          "[vulkan][gpu][compute]") {
  auto device = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis compute ping-pong test", .enableValidationLayers = true});
  REQUIRE(device.isOk());
  Device& gpu = *device.value();

  const auto compWords = loadSpirv(smokeComputeSpirvPath());
  const std::array<ComputeBindingDesc, 2> compBindings = {{
      {.binding = 0, .type = ComputeDescriptorType::StorageBuffer},
      {.binding = 1, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto compPipe = gpu.createComputePipeline({
      .computeShader = {.spirvWords = compWords.data(), .wordCount = compWords.size()},
      .bindings = compBindings,
      .pushConstantSizeBytes = sizeof(SmokePush),
  });
  REQUIRE(compPipe.isOk());

  constexpr std::size_t kCount = 8;
  constexpr std::size_t kBufBytes = kCount * sizeof(std::uint32_t);
  auto hist0 = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                 .sizeBytes = kBufBytes,
                                 .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto hist1 = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                 .sizeBytes = kBufBytes,
                                 .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto readback = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = kBufBytes});
  REQUIRE((hist0.isOk() && hist1.isOk() && readback.isOk()));

  std::array<Buffer*, 2> ping = {hist0.value().get(), hist1.value().get()};
  std::array<ResourceState, 2> states = {ResourceState::Undefined, ResourceState::Undefined};

  // Frame 0: fillBuffer(100) then 4 ping-pong frames adding +3 each -> 112.
  {
    auto cmd = gpu.createCommandList();
    REQUIRE(cmd.isOk());
    RenderGraphBuilder g;
    const auto r = g.declareResource("hist0");
    const auto p = g.declarePass("fill");
    g.writes(p, r, ResourceState::TransferDestination);
    g.setExecute(p, [&](CommandList& c) { c.fillBuffer(*ping[0], 0, kBufBytes, 100U); });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    const auto out = execute(compiled.value(),
                             {{.resource = compiled.value().resourceAt(0),
                               .incomingState = states[0],
                               .finalState = ResourceState::ComputeShaderRead,
                               .buffer = ping[0]}},
                             *cmd.value());
    states[0] = out[0];
    REQUIRE(gpu.submitCompute(std::move(cmd.value())).isOk());
    REQUIRE(gpu.waitIdle().isOk());
  }

  for (int frame = 0; frame < 4; ++frame) {
    const int srcIdx = frame % 2;
    const int dstIdx = 1 - srcIdx;
    auto cmd = gpu.createCommandList();
    REQUIRE(cmd.isOk());

    RenderGraphBuilder g;
    const auto rSrc = g.declareResource("src");
    const auto rDst = g.declareResource("dst");
    const auto pStep = g.declarePass("step");
    g.reads(pStep, rSrc, ResourceState::ComputeShaderRead);
    g.writes(pStep, rDst, ResourceState::ComputeShaderWrite);
    g.setExecute(pStep, [&](CommandList& c) {
      const SmokePush push{static_cast<std::uint32_t>(kCount), 3U};
      c.bindComputePipeline(*compPipe.value());
      c.bindComputeStorageBuffer(0, *ping[srcIdx]);
      c.bindComputeStorageBuffer(1, *ping[dstIdx]);
      c.pushComputeConstant(&push, sizeof(push));
      c.dispatch(1, 1, 1);
    });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    const auto out = execute(compiled.value(),
                             {{.resource = compiled.value().resourceAt(0),
                               .incomingState = states[srcIdx],
                               .buffer = ping[srcIdx]},
                              {.resource = compiled.value().resourceAt(1),
                               .incomingState = states[dstIdx],
                               .finalState = ResourceState::ComputeShaderRead,
                               .buffer = ping[dstIdx]}},
                             *cmd.value());
    states[srcIdx] = out[0];
    states[dstIdx] = out[1];
    REQUIRE(gpu.submitCompute(std::move(cmd.value())).isOk());
    REQUIRE(gpu.waitIdle().isOk());
  }

  // Read back final buffer (ping[0] after 4 swaps) and verify teardown + recreation.
  {
    auto cmd = gpu.createCommandList();
    REQUIRE(cmd.isOk());
    RenderGraphBuilder g;
    const auto rFinal = g.declareResource("final");
    const auto pCopy = g.declarePass("copy");
    g.reads(pCopy, rFinal, ResourceState::TransferSource);
    g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(*ping[0], *readback.value(), kBufBytes); });
    const auto compiled = g.compile();
    REQUIRE(compiled.isOk());
    execute(compiled.value(),
            {{.resource = compiled.value().resourceAt(0), .incomingState = states[0], .buffer = ping[0]}},
            *cmd.value());
    REQUIRE(gpu.submitCompute(std::move(cmd.value())).isOk());
    REQUIRE(gpu.waitIdle().isOk());
  }

  const auto* vals = static_cast<const std::uint32_t*>(readback.value()->mappedData());
  for (std::size_t i = 0; i < kCount; ++i) CHECK(vals[i] == 112U);

  compPipe.value().reset();
  hist0.value().reset();
  hist1.value().reset();
  auto recreated = gpu.createComputePipeline({
      .computeShader = {.spirvWords = compWords.data(), .wordCount = compWords.size()},
      .bindings = compBindings,
      .pushConstantSizeBytes = sizeof(SmokePush),
  });
  REQUIRE(recreated.isOk());
}

TEST_CASE("Spec 0256 GPU: compute shader samples HdrColorTarget and depth Texture via RenderGraph",
          "[vulkan][gpu][compute]") {
  auto device = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis compute image sample test", .enableValidationLayers = true});
  REQUIRE(device.isOk());
  Device& gpu = *device.value();

  const std::filesystem::path fixtureDir(ATLANTIS_COMPUTE_FIXTURE_SHADER_DIR);
  const auto compWords = loadSpirv(fixtureDir / "compute_sample_images.comp.spv");
  const std::array<ComputeBindingDesc, 3> bindingsDesc = {{
      {.binding = 0, .type = ComputeDescriptorType::SampledTexture},
      {.binding = 1, .type = ComputeDescriptorType::SampledTexture},
      {.binding = 2, .type = ComputeDescriptorType::StorageBuffer},
  }};
  auto compPipe = gpu.createComputePipeline({
      .computeShader = {.spirvWords = compWords.data(), .wordCount = compWords.size()},
      .bindings = bindingsDesc,
      .debugName = "compute_sample_images",
  });
  REQUIRE(compPipe.isOk());

  constexpr Extent2D kExtent{8, 8};
  auto hdr = gpu.createHdrColorTarget({.extent = kExtent});
  auto depth = gpu.createTexture({.extent = kExtent, .sampled = true});
  auto sampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  auto outSsbo = gpu.createBuffer({.purpose = BufferPurpose::StorageReadWrite,
                                   .sizeBytes = 4 * sizeof(float),
                                   .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto readback = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = 4 * sizeof(float)});
  REQUIRE((hdr.isOk() && depth.isOk() && sampler.isOk() && outSsbo.isOk() && readback.isOk()));

  auto cmd = gpu.createCommandList();
  REQUIRE(cmd.isOk());

  RenderGraphBuilder g;
  const auto rHdr = g.declareResource("hdr");
  const auto rDepth = g.declareResource("depth");
  const auto rOut = g.declareResource("out");

  const auto pClear = g.declarePass("clear_hdr_depth");
  g.writes(pClear, rHdr, ResourceState::ColorAttachmentOutput);
  g.writes(pClear, rDepth, ResourceState::DepthAttachmentReadWrite);

  const auto pSample = g.declarePass("cs_sample");
  g.reads(pSample, rHdr, ResourceState::ComputeShaderSampledRead);
  g.reads(pSample, rDepth, ResourceState::ComputeShaderSampledRead);
  g.writes(pSample, rOut, ResourceState::ComputeShaderWrite);
  g.setExecute(pSample, [&](CommandList& c) {
    c.bindComputePipeline(*compPipe.value());
    c.bindComputeTexture(0, *hdr.value(), *sampler.value());
    c.bindComputeDepthTexture(1, *depth.value(), *sampler.value());
    c.bindComputeStorageBuffer(2, *outSsbo.value());
    c.dispatch(1, 1, 1);
  });

  const auto pCopy = g.declarePass("copy_out");
  g.reads(pCopy, rOut, ResourceState::TransferSource);
  g.setExecute(pCopy, [&](CommandList& c) { c.copyBuffer(*outSsbo.value(), *readback.value(), 4 * sizeof(float)); });

  const auto compiled = g.compile();
  REQUIRE(compiled.isOk());
  const std::vector<ResourceBinding> bindings = {
      {.resource = compiled.value().resourceAt(0),
       .colorClear = {0.25f, 0.5f, 0.75f, 1.0f},
       .hdrColorTarget = hdr.value().get(),
       .finalState = ResourceState::ShaderRead},
      {.resource = compiled.value().resourceAt(1),
       .depthTexture = depth.value().get(),
       .depthClear = 0.625f,
       .finalState = ResourceState::ShaderRead},
      {.resource = compiled.value().resourceAt(2), .buffer = outSsbo.value().get()},
  };
  execute(compiled.value(), bindings, *cmd.value());
  REQUIRE(gpu.submitCompute(std::move(cmd.value())).isOk());
  REQUIRE(gpu.waitIdle().isOk());

  const auto* result = static_cast<const float*>(readback.value()->mappedData());
  REQUIRE(result != nullptr);
  CHECK(result[0] == Catch::Approx(0.25f).margin(1e-3f));
  CHECK(result[1] == Catch::Approx(0.50f).margin(1e-3f));
  CHECK(result[2] == Catch::Approx(0.75f).margin(1e-3f));
  CHECK(result[3] == Catch::Approx(0.625f).margin(1e-3f));
}
