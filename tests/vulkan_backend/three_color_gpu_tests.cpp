#include <atlantis/assert.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <fstream>
#include <string>
#include <utility>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using namespace atlantis::rhi;
using namespace atlantis::render_graph;

constexpr Extent2D kExtent{16, 16};
constexpr std::array<float, 16> kIdentity{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
constexpr std::array<std::uint16_t, 6> kIndices{0, 1, 2, 2, 1, 3};
constexpr float kQuad[] = {
    -1, -1, .25f, .25f, .5f, .75f,
     0, -1, .25f, .25f, .5f, .75f,
    -1,  1, .25f, .25f, .5f, .75f,
     0,  1, .25f, .25f, .5f, .75f,
};
constexpr float kFullscreen[] = {-1, -1, 3, -1, -1, 3};

std::vector<std::uint32_t> loadWords(const char* name) {
  std::ifstream file(std::string(ATLANTIS_THREE_COLOR_SHADER_DIR) + "/" + name,
                     std::ios::binary | std::ios::ate);
  REQUIRE(file.is_open());
  const auto size = file.tellg();
  REQUIRE(size > 0);
  REQUIRE(size % 4 == 0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(size) / 4);
  file.seekg(0);
  file.read(reinterpret_cast<char*>(words.data()), size);
  REQUIRE(file.good());
  return words;
}

}  // namespace

TEST_CASE("Three HDR attachments clear, draw and remain ordered when sampled through RenderGraph",
          "[vulkan][gpu][three_color]") {
  auto device = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis ordered HDR attachment fixture", .enableValidationLayers = true});
  REQUIRE(device.isOk());
  Device& gpu = *device.value();

  bool legacy = false;
  bool rejectMismatch = false;
  SECTION("neutral pipeline layout") {}
  SECTION("legacy SSGI pipeline layout") { legacy = true; }
  SECTION("incompatible pipeline cannot be submitted") { rejectMismatch = true; }

  const auto writeVertex = loadWords("three_color_write.vert.spv");
  const auto writeFragment = loadWords("three_color_write.frag.spv");
  const auto readVertex = loadWords("three_color_read.vert.spv");
  const auto readFragment = loadWords("three_color_read.frag.spv");
  PipelineCreateParams writerParams{
      .vertexShader = {.spirvWords = writeVertex.data(), .wordCount = writeVertex.size()},
      .fragmentShader = {.spirvWords = writeFragment.data(), .wordCount = writeFragment.size()},
      .vertexInputLayout = {.strideBytes = 6 * sizeof(float),
          .attributes = {{.location = 0, .offsetBytes = 0, .format = VertexAttributeFormat::Float3},
                         {.location = 1, .offsetBytes = 3 * sizeof(float), .format = VertexAttributeFormat::Float3}}},
      .colorFormat = HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(kIdentity),
      .hasDiffuseGiAttachments = legacy,
      .colorAttachmentLayout = legacy ? ColorAttachmentLayout::Default : ColorAttachmentLayout::ThreeHdr,
  };
  auto writer = gpu.createPipeline(writerParams);
  REQUIRE(writer.isOk());
  auto invalidParams = writerParams;
  invalidParams.colorFormat = Format::Rgba8Unorm;
  CHECK(gpu.createPipeline(invalidParams).isErr());
  invalidParams = writerParams;
  invalidParams.colorBlendMode = ColorBlendMode::AlphaBlend;
  CHECK(gpu.createPipeline(invalidParams).isErr());
  invalidParams.colorBlendMode = ColorBlendMode::PremultipliedAlpha;
  CHECK(gpu.createPipeline(invalidParams).isErr());
  auto reader = gpu.createPipeline({
      .vertexShader = {.spirvWords = readVertex.data(), .wordCount = readVertex.size()},
      .fragmentShader = {.spirvWords = readFragment.data(), .wordCount = readFragment.size()},
      .vertexInputLayout = {.strideBytes = 2 * sizeof(float),
          .attributes = {{.location = 0, .offsetBytes = 0, .format = VertexAttributeFormat::Float2}}},
      .colorFormat = Format::Rgba8Unorm,
      .pushConstantSizeBytes = sizeof(atlantis::renderer::ScreenSpaceDiffuseGiConstants),
      .sampledTextureBindingCount = 4,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
  });
  REQUIRE(reader.isOk());

  auto a = gpu.createHdrColorTarget({.extent = kExtent});
  auto b = gpu.createHdrColorTarget({.extent = kExtent});
  auto c = gpu.createHdrColorTarget({.extent = kExtent});
  auto depth = gpu.createTexture({.extent = kExtent, .sampled = true});
  auto sampler = gpu.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  auto output = gpu.createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(a.isOk());
  REQUIRE(b.isOk());
  REQUIRE(c.isOk());
  REQUIRE(depth.isOk());
  REQUIRE(sampler.isOk());
  REQUIRE(output.isOk());
  auto target = output.value()->acquireTarget();
  REQUIRE(target.isOk());

  auto upload = [&](BufferPurpose purpose, const void* data, std::size_t size) {
    auto buffer = gpu.createBuffer({.purpose = purpose, .sizeBytes = size});
    REQUIRE(buffer.isOk());
    std::memcpy(buffer.value()->mappedData(), data, size);
    return std::move(buffer.value());
  };
  const std::array camera{kIdentity, kIdentity};
  const auto uniforms = upload(BufferPurpose::Uniform, camera.data(), sizeof(camera));
  const auto quad = upload(BufferPurpose::Vertex, kQuad, sizeof(kQuad));
  const auto screen = upload(BufferPurpose::Vertex, kFullscreen, sizeof(kFullscreen));
  const auto indices = upload(BufferPurpose::Index, kIndices.data(), sizeof(kIndices));
  constexpr auto kByteCount = std::size_t{kExtent.width} * kExtent.height * 4;
  auto readback = gpu.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = kByteCount});
  REQUIRE(readback.isOk());
  auto commands = gpu.createCommandList();
  REQUIRE(commands.isOk());

  RenderGraphBuilder graph;
  const auto color2 = graph.declareResource("location 2");
  const auto z = graph.declareResource("D32");
  const auto color0 = graph.declareResource("location 0");
  const auto color1 = graph.declareResource("location 1");
  const auto visible = graph.declareResource("inspection output");
  const auto draw = graph.declarePass("ordered HDR");
  graph.writes(draw, color0, ResourceState::ColorAttachmentOutput);
  graph.writes(draw, z, ResourceState::DepthAttachmentReadWrite);
  graph.writes(draw, color1, ResourceState::ColorAttachmentOutput);
  graph.writes(draw, color2, ResourceState::ColorAttachmentOutput);
  graph.setExecute(draw, [&](CommandList& cmd) {
    if (rejectMismatch) {
      cmd.bindPipeline(*reader.value());
      return;
    }
    cmd.bindPipeline(*writer.value());
    cmd.bindVertexBuffer(*quad);
    cmd.bindIndexBuffer(*indices);
    cmd.bindUniformBuffer(*uniforms);
    cmd.pushConstant(kIdentity.data(), sizeof(kIdentity));
    cmd.drawIndexed(6);
  });
  if (!rejectMismatch) {
    const auto inspect = graph.declarePass("inspect locations and depth");
    graph.reads(inspect, color0, ResourceState::ShaderRead);
    graph.reads(inspect, color1, ResourceState::ShaderRead);
    graph.reads(inspect, color2, ResourceState::ShaderRead);
    graph.reads(inspect, z, ResourceState::ShaderRead);
    graph.writes(inspect, visible, ResourceState::ColorAttachmentOutput);
    graph.setExecute(inspect, [&](CommandList& cmd) {
      const atlantis::renderer::ScreenSpaceDiffuseGiConstants settings{
          .projection = {.extent = {kExtent.width, kExtent.height}}, .viewDown = {}};
      cmd.bindPipeline(*reader.value());
      cmd.bindVertexBuffer(*screen);
      cmd.bindIndexBuffer(*indices);
      cmd.bindTexture(0, *a.value(), *sampler.value());
      cmd.bindTexture(1, *b.value(), *sampler.value());
      cmd.bindTexture(2, *c.value(), *sampler.value());
      cmd.bindDepthTexture(3, *depth.value(), *sampler.value());
      cmd.pushConstant(&settings, sizeof(settings));
      cmd.drawIndexed(3);
    });
  }
  const auto compiled = graph.compile();
  REQUIRE(compiled.isOk());
  const auto& pass = compiled.value();
  const std::vector<ResourceBinding> bindings{
      {.resource = pass.resourceAt(4), .target = target.value().get(), .finalState = ResourceState::TransferSource},
      {.resource = pass.resourceAt(3), .hdrColorTarget = b.value().get()},
      {.resource = pass.resourceAt(0), .hdrColorTarget = c.value().get()},
      {.resource = pass.resourceAt(2), .colorClear = {.125f, .25f, .375f, .5f}, .hdrColorTarget = a.value().get()},
      {.resource = pass.resourceAt(1), .depthTexture = depth.value().get(), .depthClear = .75f},
  };
  if (rejectMismatch) {
    std::vector<atlantis::AssertFailureInfo> failures;
    auto previous = atlantis::assertions::setFailureHandler([&](const auto& failure) { failures.push_back(failure); });
    execute(pass, bindings, *commands.value());
    atlantis::assertions::setFailureHandler(std::move(previous));
    CHECK(failures.size() == 1);
    CHECK(gpu.submit(std::move(commands.value()), *target.value()).isErr());
    return;
  }

  const auto endStates = execute(pass, bindings, *commands.value());
  RenderGraphBuilder copy;
  const auto copyResource = copy.declareResource("readback source");
  const auto copyPass = copy.declarePass("read fixture");
  copy.writes(copyPass, copyResource, ResourceState::TransferSource);
  copy.setExecute(copyPass, [&](CommandList& cmd) { cmd.copyRenderTargetToBuffer(*target.value(), *readback.value()); });
  const auto compiledCopy = copy.compile();
  REQUIRE(compiledCopy.isOk());
  execute(compiledCopy.value(), {{.resource = compiledCopy.value().resourceAt(0), .target = target.value().get(),
                                  .incomingState = endStates[0]}}, *commands.value());
  REQUIRE(gpu.submit(std::move(commands.value()), *target.value()).isOk());
  REQUIRE(gpu.waitIdle().isOk());
  const auto* pixels = static_cast<const std::uint8_t*>(readback.value()->mappedData());
  REQUIRE(pixels != nullptr);
  CHECK(std::all_of(pixels, pixels + kByteCount, [](std::uint8_t value) { return value == 255; }));
}
