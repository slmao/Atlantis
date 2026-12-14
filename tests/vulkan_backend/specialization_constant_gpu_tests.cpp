// Spec 0197 / ADR 0238 D1: GPU integration tests for RHI/Vulkan specialization constants.
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/types.h>
#include <atlantis/shader_system/reflection_loader.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>

#include <array>
#include <bit>
#include <cstdint>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using namespace atlantis::rhi;
using namespace atlantis::render_graph;

constexpr Extent2D kExtent{16, 16};
constexpr std::array<float, 6> kFullscreenTriangle{-1.0f, -1.0f, 3.0f, -1.0f, -1.0f, 3.0f};
constexpr std::array<std::uint16_t, 3> kIndices{0, 1, 2};

std::vector<std::uint32_t> loadSpecShaderWords(const char* name) {
  std::ifstream file(std::string(ATLANTIS_SPEC_CONSTANT_SHADER_DIR) + "/" + name, std::ios::binary | std::ios::ate);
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

TEST_CASE("Specialization constants select distinct fragment behavior on one SPIR-V module under Fatal VVL",
          "[vulkan_backend][gpu][specialization_constant]") {
  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Specialization Constant GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  Device& gpu = *deviceResult.value();

  const auto vertexSpirv = loadSpecShaderWords("spec_constant_probe.vert.spv");
  const auto fragmentSpirv = loadSpecShaderWords("spec_constant_probe.frag.spv");

  const auto fragRefl = atlantis::shader_system::loadReflectionMetadata(
      std::string(ATLANTIS_SPEC_CONSTANT_SHADER_DIR) + "/spec_constant_probe.frag.refl.json");
  REQUIRE(fragRefl.isOk());
  REQUIRE(fragRefl.value().specializationConstants.size() == 2);
  CHECK(fragRefl.value().specializationConstants[0].constantId == 0);
  CHECK(fragRefl.value().specializationConstants[0].type == atlantis::shader_system::SpecializationConstantType::Bool);
  CHECK(fragRefl.value().specializationConstants[1].constantId == 1);
  CHECK(fragRefl.value().specializationConstants[1].type ==
        atlantis::shader_system::SpecializationConstantType::Float32);

  const VertexInputLayout layout{
      .strideBytes = sizeof(float) * 2,
      .attributes = {{.location = 0, .offsetBytes = 0, .format = VertexAttributeFormat::Float2}},
  };

  SECTION("Duplicate constantId in one stage is rejected cleanly with PipelineCreationFailed") {
    const std::array<SpecializationConstant, 2> dup{{{.constantId = 0, .value = 0}, {.constantId = 0, .value = 1}}};
    const auto bad = gpu.createPipeline({
        .vertexShader = {vertexSpirv.data(), vertexSpirv.size()},
        .fragmentShader = {fragmentSpirv.data(), fragmentSpirv.size()},
        .vertexInputLayout = layout,
        .colorFormat = Format::Rgba8Unorm,
        .pushConstantSizeBytes = sizeof(float) * 16,
        .sampledTextureBindingCount = 0,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = false,
        .fragmentSpecializationConstants = dup,
    });
    REQUIRE(bad.isErr());
    CHECK(bad.error() == PipelineCreateError::PipelineCreationFailed);
  }

  SECTION("Same SPIR-V renders distinct RGBA outputs for different bool/float specialization constants") {
    auto vb = gpu.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(kFullscreenTriangle)});
    auto ib = gpu.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(kIndices)});
    auto target = gpu.createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
    auto readback = gpu.createBuffer(
        {.purpose = BufferPurpose::Readback, .sizeBytes = static_cast<std::size_t>(kExtent.width) * kExtent.height * 4});
    REQUIRE((vb.isOk() && ib.isOk() && target.isOk() && readback.isOk()));
    std::memcpy(vb.value()->mappedData(), kFullscreenTriangle.data(), sizeof(kFullscreenTriangle));
    std::memcpy(ib.value()->mappedData(), kIndices.data(), sizeof(kIndices));

    const auto renderAndReadCenter = [&](std::span<const SpecializationConstant> constants) {
      auto pipeline = gpu.createPipeline({
          .vertexShader = {vertexSpirv.data(), vertexSpirv.size()},
          .fragmentShader = {fragmentSpirv.data(), fragmentSpirv.size()},
          .vertexInputLayout = layout,
          .colorFormat = Format::Rgba8Unorm,
          .pushConstantSizeBytes = sizeof(float) * 16,
          .sampledTextureBindingCount = 0,
          .hasCameraUniformBinding = false,
          .hasDepthAttachment = false,
          .fragmentSpecializationConstants = constants,
      });
      REQUIRE(pipeline.isOk());

      auto acquired = target.value()->acquireTarget();
      REQUIRE(acquired.isOk());
      auto cmd = gpu.createCommandList();
      REQUIRE(cmd.isOk());

      RenderGraphBuilder builder;
      const auto colorRes = builder.declareResource("color");
      const auto drawPass = builder.declarePass("draw");
      builder.writes(drawPass, colorRes, ResourceState::ColorAttachmentOutput);
      builder.setExecute(drawPass, [&](CommandList& c) {
        c.bindPipeline(*pipeline.value());
        c.bindVertexBuffer(*vb.value());
        c.bindIndexBuffer(*ib.value());
        c.drawIndexed(3);
      });
      const auto compiled = builder.compile();
      REQUIRE(compiled.isOk());
      const std::vector<ResourceBinding> bindings{
          {.resource = compiled.value().resourceAt(0),
           .target = acquired.value().get(),
           .finalState = ResourceState::TransferSource},
      };
      execute(compiled.value(), bindings, *cmd.value());
      cmd.value()->copyRenderTargetToBuffer(*acquired.value(), *readback.value());

      REQUIRE(gpu.submit(std::move(cmd.value()), *acquired.value()).isOk());
      REQUIRE(gpu.waitIdle().isOk());

      const auto* bytes = static_cast<const std::uint8_t*>(readback.value()->mappedData());
      const std::size_t idx = (static_cast<std::size_t>(kExtent.height / 2) * kExtent.width + kExtent.width / 2) * 4;
      return std::array<std::uint8_t, 4>{bytes[idx], bytes[idx + 1], bytes[idx + 2], bytes[idx + 3]};
    };

    const auto defaultPixel = renderAndReadCenter({});
    CHECK(defaultPixel[0] == 255);
    CHECK(defaultPixel[1] == 0);
    CHECK(defaultPixel[2] == 0);
    CHECK(defaultPixel[3] == 255);

    const std::array<SpecializationConstant, 2> greenBlue{{
        {.constantId = 0, .value = 1u},
        {.constantId = 1, .value = std::bit_cast<std::uint32_t>(1.0f)},
    }};
    const auto specializedPixel = renderAndReadCenter(greenBlue);
    CHECK(specializedPixel[0] == 0);
    CHECK(specializedPixel[1] == 255);
    CHECK(specializedPixel[2] == 255);
    CHECK(specializedPixel[3] == 255);
  }

  REQUIRE(gpu.waitIdle().isOk());
}
