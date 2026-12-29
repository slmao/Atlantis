// Spec 0247 / ADR 0288: real-GPU verification of static-mesh hardware GPU instancing
// (invalid layout rejection, Forward/Deferred/single-map-shadow/CSM-opaque/CSM-mask pixel parity
// under non-uniform scales, profiling counters, and SceneRenderPipeline lazy allocation under Fatal VVL).

#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/render_target.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/shadow_map.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/rhi/types.h>
#include <atlantis/shader_system/shader_manifest.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <memory>
#include <optional>
#include <string>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using atlantis::renderer::DirectionalShadowCascadeInput;
using atlantis::renderer::DrawItem;
using atlantis::renderer::FrameRenderParams;
using atlantis::renderer::InstancingInput;
using atlantis::renderer::LiveViewRecordBindings;
using atlantis::renderer::Material;
using atlantis::renderer::MaterialAlphaMode;
using atlantis::renderer::MaterialEnvironmentBinding;
using atlantis::renderer::MaterialPushConstantLayout;
using atlantis::renderer::Mesh;
using atlantis::renderer::PreparedLiveView;
using atlantis::renderer::Renderer;
using atlantis::renderer::RenderPipelineShaderSet;
using atlantis::renderer::SceneRenderPipeline;
using atlantis::renderer::SceneRenderView;
using atlantis::renderer::ShaderPairBlob;
using atlantis::rhi::AddressMode;
using atlantis::rhi::Buffer;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::DepthFormat;
using atlantis::rhi::Device;
using atlantis::rhi::Extent2D;
using atlantis::rhi::Filter;
using atlantis::rhi::Format;
using atlantis::rhi::HdrFormat;
using atlantis::rhi::IndexType;
using atlantis::rhi::MipFilter;
using atlantis::rhi::PipelineCreateError;
using atlantis::rhi::ResourceState;
using atlantis::rhi::SampledTexture;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::Sampler;
using atlantis::rhi::VertexAttribute;
using atlantis::rhi::VertexAttributeFormat;
using atlantis::rhi::VertexInputLayout;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformBytes = 14816;

struct PbrVertex {
  float pos[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(sizeof(PbrVertex) == 48);

[[nodiscard]] VertexInputLayout pbrNormalMapLayout() {
  return {sizeof(PbrVertex),
          {{0, offsetof(PbrVertex, pos), VertexAttributeFormat::Float3},
           {1, offsetof(PbrVertex, uv), VertexAttributeFormat::Float2},
           {2, offsetof(PbrVertex, normal), VertexAttributeFormat::Float3},
           {3, offsetof(PbrVertex, tangent), VertexAttributeFormat::Float4}}};
}

[[nodiscard]] VertexInputLayout shadowPosLayout() {
  return {sizeof(PbrVertex), {{0, offsetof(PbrVertex, pos), VertexAttributeFormat::Float3}}};
}

[[nodiscard]] VertexInputLayout unlitUvLayout() {
  return {sizeof(PbrVertex),
          {{0, offsetof(PbrVertex, pos), VertexAttributeFormat::Float3},
           {1, offsetof(PbrVertex, uv), VertexAttributeFormat::Float2}}};
}

[[nodiscard]] VertexInputLayout fullscreenLayout() {
  return {sizeof(float) * 2, {{0, 0, VertexAttributeFormat::Float2}}};
}

[[nodiscard]] std::vector<std::uint32_t> readSpirv(const std::filesystem::path& path) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  REQUIRE(in.is_open());
  const auto bytes = in.tellg();
  REQUIRE(bytes > 0);
  REQUIRE(bytes % 4 == 0);
  in.seekg(0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4);
  REQUIRE(in.read(reinterpret_cast<char*>(words.data()), bytes).good());
  return words;
}

[[nodiscard]] std::array<float, 16> makeTrs(float tx, float ty, float tz, float rx, float ry, float sx, float sy,
                                            float sz) {
  const float cx = std::cos(rx), sxr = std::sin(rx);
  const float cy = std::cos(ry), syr = std::sin(ry);
  // R = Ry * Rx, column-major, then scale columns by (sx, sy, sz).
  return {
      cy * sx,
      0.0f,
      -syr * sx,
      0.0f,
      syr * sxr * sy,
      cx * sy,
      cy * sxr * sy,
      0.0f,
      syr * cx * sz,
      -sxr * sz,
      cy * cx * sz,
      0.0f,
      tx,
      ty,
      tz,
      1.0f,
  };
}

[[nodiscard]] std::array<float, 16> makeOrtho(float halfW, float halfH, float nearZ, float farZ) {
  return {
      1.0f / halfW, 0.0f, 0.0f, 0.0f,
      0.0f, -1.0f / halfH, 0.0f, 0.0f,
      0.0f, 0.0f, -1.0f / (farZ - nearZ), 0.0f,
      0.0f, 0.0f, nearZ / (nearZ - farZ), 1.0f,
  };
}

[[nodiscard]] std::array<float, 16> makePerspective(float fovRad, float aspect, float nearZ, float farZ) {
  const float f = 1.0f / std::tan(fovRad * 0.5f);
  return {
      f / aspect, 0.0f, 0.0f, 0.0f,
      0.0f, -f, 0.0f, 0.0f,
      0.0f, 0.0f, farZ / (nearZ - farZ), -1.0f,
      0.0f, 0.0f, (farZ * nearZ) / (nearZ - farZ), 0.0f,
  };
}

[[nodiscard]] std::array<float, 16> makeTranslation(float tx, float ty, float tz) {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, tx, ty, tz, 1};
}

[[nodiscard]] std::array<float, 16> mulMat4(const std::array<float, 16>& a, const std::array<float, 16>& b) {
  std::array<float, 16> r{};
  for (std::size_t col = 0; col < 4; ++col) {
    for (std::size_t row = 0; row < 4; ++row) {
      for (std::size_t k = 0; k < 4; ++k) r[col * 4 + row] += a[k * 4 + row] * b[col * 4 + k];
    }
  }
  return r;
}

[[nodiscard]] Mesh createBoxMesh(Device& device) {
  // 2-face angled wedge/box mesh with valid normals, UVs, and tangents so normal mapping & lighting are exercised.
  const std::array<PbrVertex, 8> verts{{
      {{-0.5f, -0.5f, 0.5f}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.5f, -0.5f, 0.5f}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.5f, 0.5f, 0.5f}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-0.5f, 0.5f, 0.5f}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-0.5f, 0.5f, 0.5f}, {0.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.5f, 0.5f, 0.5f}, {1.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.5f, 0.5f, -0.5f}, {1.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-0.5f, 0.5f, -0.5f}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 12> indices{0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7};
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
  REQUIRE(vb.isOk());
  std::memcpy(vb.value()->mappedData(), verts.data(), sizeof(verts));
  auto ib = device.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(indices), .indexType = IndexType::Uint16});
  REQUIRE(ib.isOk());
  std::memcpy(ib.value()->mappedData(), indices.data(), sizeof(indices));
  return Mesh(std::move(vb.value()), std::move(ib.value()), static_cast<std::uint32_t>(indices.size()),
              {0.0f, 0.0f, 0.0f}, atlantis::renderer::MeshLocalBounds{{-0.5f, -0.5f, -0.5f}, {0.5f, 0.5f, 0.5f}});
}

[[nodiscard]] std::unique_ptr<SampledTexture> uploadTexture4x4(Device& device, SampledTextureFormat fmt,
                                                               const std::array<std::uint8_t, 4 * 4 * 4>& rgba) {
  auto tex = device.createSampledTexture({.extent = {4, 4}, .format = fmt, .mipLevelCount = 1});
  REQUIRE(tex.isOk());
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = rgba.size()});
  REQUIRE(staging.isOk());
  std::memcpy(staging.value()->mappedData(), rgba.data(), rgba.size());

  auto target = device.createOffscreenTarget({.extent = {4, 4}, .format = Format::Rgba8Unorm});
  REQUIRE(target.isOk());
  auto acquired = target.value()->acquireTarget();
  REQUIRE(acquired.isOk());
  auto cmd = device.createCommandList();
  REQUIRE(cmd.isOk());

  atlantis::render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("tex");
  const auto pass = builder.declarePass("upload");
  builder.writes(pass, res, ResourceState::TransferDestination);
  builder.setExecute(pass, [&](atlantis::rhi::CommandList& c) {
    c.copyBufferToTexture(*staging.value(), *tex.value());
  });
  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());
  const std::vector<atlantis::render_graph::ResourceBinding> bindings{
      {.resource = compiled.value().resourceAt(0),
       .sampledTexture = tex.value().get(),
       .incomingState = ResourceState::Undefined,
       .finalState = ResourceState::ShaderRead}};
  atlantis::render_graph::execute(compiled.value(), bindings, *cmd.value());
  auto sub = device.submit(std::move(cmd.value()), *acquired.value());
  REQUIRE(sub.isOk());
  REQUIRE(device.waitIdle().isOk());
  return std::move(tex.value());
}

void writeCameraAndLightUniform(Buffer& cameraBuf, Buffer& shadowLightBuf, const std::array<float, 16>& view,
                                const std::array<float, 16>& proj, const std::array<float, 16>& lightView,
                                const std::array<float, 16>& lightProj) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  std::memcpy(dst + 0, view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  const std::uint32_t dirCount = 1;
  std::memcpy(dst + 128, &dirCount, 4);
  // DirectionalLightGpu at offset 144: direction(float3), shadowPcf(float), color(float3), intensity(float).
  const std::array<float, 8> dirLight{0.35f, -0.80f, -0.48f, 0.0f, 1.0f, 0.96f, 0.90f, 3.0f};
  std::memcpy(dst + 144, dirLight.data(), sizeof(dirLight));
  // cameraWorldPosition at offset 2224:
  const std::array<float, 3> camPos{0.0f, 1.5f, 8.0f};
  std::memcpy(dst + 2224, camPos.data(), sizeof(camPos));
  // lightSpaceView @ 2384, lightSpaceProjection @ 2448:
  std::memcpy(dst + 2384, lightView.data(), 64);
  std::memcpy(dst + 2448, lightProj.data(), 64);

  auto* lightDst = static_cast<std::uint8_t*>(shadowLightBuf.mappedData());
  std::memcpy(lightDst + 0, lightView.data(), 64);
  std::memcpy(lightDst + 64, lightProj.data(), 64);
}

[[nodiscard]] std::vector<std::uint8_t> readbackTarget(Device& device, atlantis::rhi::RenderTarget& target,
                                                       Extent2D extent) {
  const std::size_t bytes = static_cast<std::size_t>(extent.width) * extent.height * 4U;
  auto readback = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  REQUIRE(readback.isOk());
  auto cmd = device.createCommandList();
  REQUIRE(cmd.isOk());
  atlantis::render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("color");
  const auto pass = builder.declarePass("copy");
  builder.writes(pass, res, ResourceState::TransferSource);
  builder.setExecute(pass, [&](atlantis::rhi::CommandList& c) {
    c.copyRenderTargetToBuffer(target, *readback.value());
  });
  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());
  const std::vector<atlantis::render_graph::ResourceBinding> bindings{
      {.resource = compiled.value().resourceAt(0),
       .target = &target,
       .incomingState = ResourceState::TransferSource}};
  atlantis::render_graph::execute(compiled.value(), bindings, *cmd.value());
  auto sub = device.submit(std::move(cmd.value()), target);
  REQUIRE(sub.isOk());
  REQUIRE(device.waitIdle().isOk());
  std::vector<std::uint8_t> pixels(bytes);
  std::memcpy(pixels.data(), readback.value()->mappedData(), bytes);
  return pixels;
}

}  // namespace

TEST_CASE("VulkanDevice::createPipeline() rejects invalid per-instance vertex input layouts",
          "[vulkan_backend][gpu][instancing]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Instancing Layout Validation Test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  std::unique_ptr<Device> device = std::move(deviceRes.value());

  const auto vert = readSpirv(*manifest.resolveVertexSpirv("instanced/minimal_mesh"));
  const auto frag = readSpirv(*manifest.resolveFragmentSpirv("instanced/minimal_mesh"));

  SECTION("rejects non-empty instanceAttributes with zero instanceStrideBytes") {
    VertexInputLayout badLayout{
        24,
        {{0, 0, VertexAttributeFormat::Float3}, {1, 12, VertexAttributeFormat::Float3}},
        0,  // invalid zero stride
        {{4, 0, VertexAttributeFormat::Float4}},
    };
    auto res = device->createPipeline({
        .vertexShader = {vert.data(), vert.size()},
        .fragmentShader = {frag.data(), frag.size()},
        .vertexInputLayout = badLayout,
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
    });
    REQUIRE(res.isErr());
    CHECK(res.error() == PipelineCreateError::PipelineCreationFailed);
  }

  SECTION("rejects duplicate attribute locations across per-vertex and per-instance bindings") {
    VertexInputLayout dupLayout{
        24,
        {{0, 0, VertexAttributeFormat::Float3}, {1, 12, VertexAttributeFormat::Float3}},
        64,
        {{1, 0, VertexAttributeFormat::Float4}},  // collides with per-vertex location 1
    };
    auto res = device->createPipeline({
        .vertexShader = {vert.data(), vert.size()},
        .fragmentShader = {frag.data(), frag.size()},
        .vertexInputLayout = dupLayout,
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
    });
    REQUIRE(res.isErr());
    CHECK(res.error() == PipelineCreateError::PipelineCreationFailed);
  }
}

TEST_CASE("Hardware GPU instancing matches single-draw push-constant pixels for PBR normal-mapped meshes and shadows",
          "[vulkan_backend][gpu][instancing]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Instancing Parity GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  std::unique_ptr<Device> device = std::move(deviceRes.value());

  constexpr Extent2D kExtent{256, 256};
  auto offscreen = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());
  auto hdr = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
  REQUIRE(hdr.isOk());
  auto depth = device->createTexture({.extent = kExtent, .format = DepthFormat::D32Sfloat});
  REQUIRE(depth.isOk());
  auto shadowMap = device->createShadowMap({.extent = {512, 512}, .format = DepthFormat::D32Sfloat});
  REQUIRE(shadowMap.isOk());
  auto shadowSampler = device->createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(shadowSampler.isOk());
  auto outSampler = device->createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(outSampler.isOk());
  auto matSampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
  REQUIRE(matSampler.isOk());

  // 4x4 checkerboard albedo + angled tangent-space normal map + white emissive default.
  std::array<std::uint8_t, 64> albedoBytes{};
  std::array<std::uint8_t, 64> normalBytes{};
  std::array<std::uint8_t, 64> emissiveBytes{};
  for (std::size_t i = 0; i < 16; ++i) {
    const bool checker = ((i / 4) + (i % 4)) % 2 == 0;
    albedoBytes[i * 4 + 0] = checker ? 220 : 90;
    albedoBytes[i * 4 + 1] = checker ? 130 : 185;
    albedoBytes[i * 4 + 2] = checker ? 80 : 210;
    albedoBytes[i * 4 + 3] = 255;
    // Non-flat normal (0.3, 0.2, 0.93) encoded into [0, 255].
    normalBytes[i * 4 + 0] = 166;
    normalBytes[i * 4 + 1] = 153;
    normalBytes[i * 4 + 2] = 246;
    normalBytes[i * 4 + 3] = 255;
    emissiveBytes[i * 4 + 0] = 255;
    emissiveBytes[i * 4 + 1] = 255;
    emissiveBytes[i * 4 + 2] = 255;
    emissiveBytes[i * 4 + 3] = 255;
  }
  auto albedoTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, albedoBytes);
  auto normalTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Unorm, normalBytes);
  auto emissiveTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, emissiveBytes);

  const auto pbrVert = readSpirv(*manifest.resolveVertexSpirv("pbr_direct_lit_normal_map"));
  const auto pbrFrag = readSpirv(*manifest.resolveFragmentSpirv("pbr_direct_lit_normal_map"));
  const auto instPbrVert = readSpirv(*manifest.resolveVertexSpirv("instanced/lit_pbr_normal_map"));
  const auto shadowVert = readSpirv(*manifest.resolveVertexSpirv("shadow_cast"));
  const auto shadowFrag = readSpirv(*manifest.resolveFragmentSpirv("shadow_cast"));
  const auto instShadowVert = readSpirv(*manifest.resolveVertexSpirv("instanced/shadow_cast"));
  const auto outVert = readSpirv(*manifest.resolveVertexSpirv("output_transform_unorm"));
  const auto outFrag = readSpirv(*manifest.resolveFragmentSpirv("output_transform_unorm"));

  auto singlePbrPipe = device->createPipeline({
      .vertexShader = {pbrVert.data(), pbrVert.size()},
      .fragmentShader = {pbrFrag.data(), pbrFrag.size()},
      .vertexInputLayout = pbrNormalMapLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 128,
      .sampledTextureBindingCount = 4,
  });
  REQUIRE(singlePbrPipe.isOk());
  auto instPbrPipe = device->createPipeline({
      .vertexShader = {instPbrVert.data(), instPbrVert.size()},
      .fragmentShader = {pbrFrag.data(), pbrFrag.size()},
      .vertexInputLayout = SceneRenderPipeline::withInstanceStream(pbrNormalMapLayout()),
      .colorFormat = HdrFormat::Rgba16Float,
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 128,
      .sampledTextureBindingCount = 4,
  });
  REQUIRE(instPbrPipe.isOk());
  auto singleShadowPipe = device->createPipeline({
      .vertexShader = {shadowVert.data(), shadowVert.size()},
      .fragmentShader = {shadowFrag.data(), shadowFrag.size()},
      .vertexInputLayout = shadowPosLayout(),
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 64,
      .hasCameraUniformBinding = true,
      .hasColorAttachment = false,
  });
  REQUIRE(singleShadowPipe.isOk());
  auto instShadowPipe = device->createPipeline({
      .vertexShader = {instShadowVert.data(), instShadowVert.size()},
      .fragmentShader = {shadowFrag.data(), shadowFrag.size()},
      .vertexInputLayout = SceneRenderPipeline::withInstanceStream(shadowPosLayout()),
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 0,
      .hasCameraUniformBinding = true,
      .hasColorAttachment = false,
  });
  REQUIRE(instShadowPipe.isOk());
  auto outPipe = device->createPipeline({
      .vertexShader = {outVert.data(), outVert.size()},
      .fragmentShader = {outFrag.data(), outFrag.size()},
      .vertexInputLayout = fullscreenLayout(),
      .colorFormat = Format::Rgba8Unorm,
      .pushConstantSizeBytes = 32,
      .sampledTextureBindingCount = 1,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
  });
  REQUIRE(outPipe.isOk());

  // Fullscreen triangle buffers.
  const std::array<float, 6> triVerts{-1.0f, -1.0f, 3.0f, -1.0f, -1.0f, 3.0f};
  const std::array<std::uint16_t, 3> triIndices{0, 1, 2};
  auto fsVb = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(triVerts)});
  auto fsIb = device->createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(triIndices)});
  REQUIRE(fsVb.isOk());
  REQUIRE(fsIb.isOk());
  std::memcpy(fsVb.value()->mappedData(), triVerts.data(), sizeof(triVerts));
  std::memcpy(fsIb.value()->mappedData(), triIndices.data(), sizeof(triIndices));

  auto camBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  auto lightBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = 128});
  auto instBuf = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = 64U * 32U});
  REQUIRE(camBuf.isOk());
  REQUIRE(lightBuf.isOk());
  REQUIRE(instBuf.isOk());

  const auto view = makeTranslation(0.0f, -1.5f, -8.0f);
  const auto proj = makePerspective(0.95f, 1.0f, 0.2f, 40.0f);
  const auto lightView = makeTranslation(0.0f, 0.0f, -10.0f);
  const auto lightProj = makeOrtho(8.0f, 8.0f, 1.0f, 25.0f);
  writeCameraAndLightUniform(*camBuf.value(), *lightBuf.value(), view, proj, lightView, lightProj);

  Mesh mesh = createBoxMesh(*device);
  Material mat(std::move(singlePbrPipe.value()), MaterialPushConstantLayout::PbrDirectLit, albedoTex.get(),
               matSampler.value().get(), {1, 1, 1, 1}, 0.25f, 0.45f, MaterialEnvironmentBinding::None, normalTex.get(),
               0, 0, {0, 0, 0}, 0, 0, 0, {0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f, emissiveTex.get());

  // 6 repeated instances with diverse rotations and non-uniform scales (including negative handedness).
  const std::vector<DrawItem> items{
      {.mesh = &mesh, .material = &mat, .objectToWorld = makeTrs(-2.6f, 0.2f, -1.0f, 0.2f, 0.4f, 1.4f, 0.7f, 1.1f)},
      {.mesh = &mesh, .material = &mat, .objectToWorld = makeTrs(-0.9f, 0.4f, -0.5f, -0.3f, 0.8f, 0.8f, 1.5f, 0.9f)},
      {.mesh = &mesh, .material = &mat, .objectToWorld = makeTrs(0.9f, 0.1f, -1.5f, 0.4f, -0.6f, 1.2f, 1.1f, 0.6f)},
      {.mesh = &mesh, .material = &mat, .objectToWorld = makeTrs(2.6f, 0.3f, -0.8f, -0.2f, -0.5f, -1.1f, 1.2f, 1.0f)},
      {.mesh = &mesh, .material = &mat, .objectToWorld = makeTrs(-1.5f, 1.9f, -2.2f, 0.5f, 0.2f, 1.6f, 0.6f, 1.3f)},
      {.mesh = &mesh, .material = &mat, .objectToWorld = makeTrs(1.6f, 1.8f, -2.0f, -0.4f, 0.7f, 0.7f, 1.4f, 1.2f)},
  };
  const std::vector<atlantis::rhi::Pipeline*> instMainPipes(items.size(), instPbrPipe.value().get());

  Renderer renderer;
#if ATLANTIS_PROFILING
  struct RecordingGuard {
    RecordingGuard() { atlantis::profile::startRecording(); }
    ~RecordingGuard() { atlantis::profile::stopRecording(); }
  } recordingGuard;
#endif
  const auto renderOne = [&](const InstancingInput* instancing, atlantis::renderer::FrameDrawStats& outStats,
                             std::uint64_t* outFrameId) {
#if ATLANTIS_PROFILING
    atlantis::profile::beginFrame();
    if (outFrameId != nullptr) *outFrameId = atlantis::profile::currentFrameId();
#else
    static_cast<void>(outFrameId);
#endif
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = renderer.drawFrame(*cmd.value(), FrameRenderParams{
        .colorTarget = *target.value(),
        .depthTarget = *depth.value(),
        .cameraUniformBuffer = *camBuf.value(),
        .drawItems = items,
        .finalColorState = ResourceState::TransferSource,
        .hdrColorTarget = *hdr.value(),
        .fullscreenTriangleVertexBuffer = *fsVb.value(),
        .fullscreenTriangleIndexBuffer = *fsIb.value(),
        .outputTransformPipeline = *outPipe.value(),
        .outputTransformSampler = *outSampler.value(),
        .shadowMap = *shadowMap.value(),
        .shadowMapSampler = *shadowSampler.value(),
        .shadowCastPipeline = *singleShadowPipe.value(),
        .shadowLightSpaceBuffer = *lightBuf.value(),
        .shadowCasterDrawItems = items,
        .cameraWorldPosition = std::array<float, 3>{0.0f, 1.5f, 8.0f},
        .instancing = instancing,
    });
    outStats = end.stats;
    auto sub = device->submit(std::move(cmd.value()), *target.value());
    REQUIRE(sub.isOk());
    REQUIRE(device->waitIdle().isOk());
    return readbackTarget(*device, *target.value(), kExtent);
  };

  atlantis::renderer::FrameDrawStats refStats{};
  std::uint64_t refFrameId = 0;
  const auto refPixels = renderOne(nullptr, refStats, &refFrameId);

  const InstancingInput instInput{
      .instanceBuffer = instBuf.value().get(),
      .maxInstances = 32,
      .mainPipelinesByDrawItem = instMainPipes,
      .shadowCastPipeline = instShadowPipe.value().get(),
  };
  atlantis::renderer::FrameDrawStats instStats{};
  std::uint64_t instFrameId = 0;
  const auto instPixels = renderOne(&instInput, instStats, &instFrameId);

  CHECK(refStats.primaryDrawn == 6U);
  CHECK(refStats.mainPassDrawCalls == 6U);
  CHECK(refStats.shadowPassDrawCalls == 6U);
  CHECK(instStats.primaryDrawn == 6U);
  CHECK(instStats.mainPassDrawCalls == 1U);
  CHECK(instStats.shadowPassDrawCalls == 1U);

#if ATLANTIS_PROFILING
  atlantis::profile::FrameRecord refRec{};
  atlantis::profile::FrameRecord instRec{};
  REQUIRE(atlantis::profile::readFrame(refFrameId, refRec));
  REQUIRE(atlantis::profile::readFrame(instFrameId, instRec));
  const auto drawCallsIdx = atlantis::profile::internName("draw_calls");
  const auto trianglesIdx = atlantis::profile::internName("triangles");
  const auto instBindIdx = atlantis::profile::internName("instance_buffer_binds");
  // Single-draw: 6 shadow + 6 main + 1 output transform = 13 draws. Instanced: 1 + 1 + 1 = 3 draws.
  CHECK(refRec.counter[drawCallsIdx] == 13.0);
  CHECK(instRec.counter[drawCallsIdx] == 3.0);
  // Both paths submit the exact same triangle count (6 instances * 4 tris * 2 passes + 1 fullscreen tri = 49).
  CHECK(refRec.counter[trianglesIdx] == 49.0);
  CHECK(instRec.counter[trianglesIdx] == 49.0);
  CHECK(refRec.counter[instBindIdx] == 0.0);
  // Bound once in the shadow pass and once in the main pass (reset across pass boundaries).
  CHECK(instRec.counter[instBindIdx] == 2.0);
#endif

  REQUIRE(refPixels.size() == instPixels.size());
  int maxChannelDiff = 0;
  std::size_t nonBgPixels = 0;
  for (std::size_t i = 0; i < refPixels.size(); i += 4) {
    if (refPixels[i] > 40 || refPixels[i + 1] > 40 || refPixels[i + 2] > 40) ++nonBgPixels;
    for (std::size_t c = 0; c < 4; ++c) {
      const int diff = std::abs(static_cast<int>(refPixels[i + c]) - static_cast<int>(instPixels[i + c]));
      maxChannelDiff = std::max(maxChannelDiff, diff);
    }
  }
  CHECK(nonBgPixels > 2000U);
  CHECK(maxChannelDiff <= 1);
  REQUIRE(device->waitIdle().isOk());
}

TEST_CASE("SceneRenderPipeline lazily allocates instancing resources only on repeated meshes and matches CSM + Mask pixels",
          "[vulkan_backend][gpu][instancing][pipeline]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis SceneRenderPipeline Instancing GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  std::unique_ptr<Device> device = std::move(deviceRes.value());

  RenderPipelineShaderSet shaders{};
  for (const auto& entry : manifest.entries) {
    shaders.artifacts[entry.id] = {manifest.rootDirectory / entry.vertexSpirv,
                                   manifest.rootDirectory / entry.fragmentSpirv};
  }
  const auto loadPair = [&](const char* id, const VertexInputLayout& layout) -> ShaderPairBlob {
    return {layout, readSpirv(*manifest.resolveVertexSpirv(id)), readSpirv(*manifest.resolveFragmentSpirv(id))};
  };
  shaders.pbrDirectLitNormalMap = loadPair("pbr_direct_lit_normal_map", pbrNormalMapLayout());
  shaders.unlitTextured = loadPair("textured_quad", unlitUvLayout());
  shaders.shadowCast = loadPair("shadow_cast", shadowPosLayout());
  shaders.outputTransformUnorm = loadPair("output_transform_unorm", fullscreenLayout());
  shaders.outputTransformSrgb = loadPair("output_transform_srgb", fullscreenLayout());
  shaders.cameraUniformBufferBytes = kCameraUniformBytes;

  auto pipelineRes = SceneRenderPipeline::create(*device, std::move(shaders), false);
  REQUIRE(pipelineRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipelineRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  constexpr Extent2D kExtent{256, 256};
  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExtent, false, std::nullopt, false);
  auto cascadePair = pipeline.createDirectionalCascadeAtlas("test-csm");
  REQUIRE(cascadePair.first != nullptr);
  view.directionalCascadeAtlas = std::move(cascadePair.first);
  view.directionalCascadeTileSize = cascadePair.second;

  auto offscreen = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());
  auto matSampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
  REQUIRE(matSampler.isOk());

  // Alpha-cutout texture (half alpha=255, half alpha=0) to exercise Mask shadow instancing.
  std::array<std::uint8_t, 64> maskAlbedo{};
  std::array<std::uint8_t, 64> flatNormal{};
  std::array<std::uint8_t, 64> whiteEmissive{};
  for (std::size_t i = 0; i < 16; ++i) {
    const bool opaqueTexel = (i % 4) < 2;
    maskAlbedo[i * 4 + 0] = 210;
    maskAlbedo[i * 4 + 1] = 180;
    maskAlbedo[i * 4 + 2] = 90;
    maskAlbedo[i * 4 + 3] = opaqueTexel ? 255 : 0;
    flatNormal[i * 4 + 0] = 128;
    flatNormal[i * 4 + 1] = 128;
    flatNormal[i * 4 + 2] = 255;
    flatNormal[i * 4 + 3] = 255;
    whiteEmissive[i * 4 + 0] = 255;
    whiteEmissive[i * 4 + 1] = 255;
    whiteEmissive[i * 4 + 2] = 255;
    whiteEmissive[i * 4 + 3] = 255;
  }
  auto albedoTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, maskAlbedo);
  auto normalTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Unorm, flatNormal);
  auto emissiveTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, whiteEmissive);

  auto makeMatPipe = [&]() {
    auto p = device->createPipeline({
        .vertexShader = {pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                         pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
        .fragmentShader = {pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                           pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
        .vertexInputLayout = pbrNormalMapLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 4,
    });
    REQUIRE(p.isOk());
    return std::move(p.value());
  };
  Material opaqueMat(makeMatPipe(), MaterialPushConstantLayout::PbrDirectLit, albedoTex.get(),
                     matSampler.value().get(), {1, 1, 1, 1}, 0.1f, 0.5f, MaterialEnvironmentBinding::None,
                     normalTex.get(), 0, 0, {0, 0, 0}, 0, 0, 0, {0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f,
                     emissiveTex.get());
  Material maskMat(makeMatPipe(), MaterialPushConstantLayout::PbrDirectLit, albedoTex.get(), matSampler.value().get(),
                   {1, 1, 1, 1}, 0.1f, 0.5f, MaterialEnvironmentBinding::None, normalTex.get(), 0, 0, {0, 0, 0}, 0, 0,
                   0, {0, 0, 0}, MaterialAlphaMode::Mask, 0.5f, emissiveTex.get());

  Mesh mesh = createBoxMesh(*device);
  auto camBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(camBuf.isOk());
  const auto viewMat = makeTranslation(0.0f, -1.0f, -7.5f);
  const auto projMat = makePerspective(0.95f, 1.0f, 0.2f, 40.0f);
  const auto lightView = makeTranslation(0.0f, 0.0f, -10.0f);
  const auto lightProj = makeOrtho(8.0f, 8.0f, 1.0f, 25.0f);
  writeCameraAndLightUniform(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), viewMat, projMat, lightView, lightProj);
  const auto cascadeVp = mulMat4(lightProj, lightView);

  PreparedLiveView prepared{};
  prepared.unjitteredCamera.worldPosition = {0.0f, 1.0f, 7.5f};

  // 1) Single-item scene allocates ZERO instance buffer memory and ZERO instanced pipelines.
  {
    const std::array<DrawItem, 1> singleItem{
        DrawItem{.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTranslation(0.0f, 0.0f, -1.0f)}};
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = pipeline.recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *camBuf.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = singleItem,
            .shadowCasterDrawItems = singleItem,
            .finalColorState = ResourceState::TransferSource,
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    CHECK(view.instanceBuffer == nullptr);
    CHECK(view.instanceCapacity == 0U);
    CHECK(view.instancedMaterialPipelines.empty());
    CHECK(end.stats.mainPassDrawCalls == 1U);
    CHECK(end.stats.shadowPassDrawCalls == 1U);
  }

  // 2) Repeated Opaque + Mask scene with 4-cascade CSM lazily allocates, coalesces, and matches non-instanced pixels.
  const std::vector<DrawItem> repeatedItems{
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(-2.4f, 0.0f, -1.0f, 0.1f, 0.3f, 1.0f, 1.0f, 1.0f)},
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(-0.8f, 0.0f, -1.0f, -0.2f, 0.5f, 1.2f, 0.8f, 1.0f)},
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(0.8f, 0.0f, -1.0f, 0.3f, -0.4f, 0.9f, 1.3f, 1.0f)},
      {.mesh = &mesh, .material = &maskMat, .objectToWorld = makeTrs(-1.6f, 1.6f, -1.2f, 0.0f, 0.2f, 1.0f, 1.0f, 1.0f)},
      {.mesh = &mesh, .material = &maskMat, .objectToWorld = makeTrs(0.0f, 1.6f, -1.2f, 0.0f, -0.2f, 1.0f, 1.0f, 1.0f)},
      {.mesh = &mesh, .material = &maskMat, .objectToWorld = makeTrs(1.6f, 1.6f, -1.2f, 0.0f, 0.4f, 1.0f, 1.0f, 1.0f)},
  };
  REQUIRE(pipeline.prepareDirectionalCascadePipelines(view.maskShadowCasters, repeatedItems,
                                                      view.maskShadowPipelinesByDrawItem));
  const DirectionalShadowCascadeInput csm{
      .atlas = *view.directionalCascadeAtlas,
      .opaquePipeline = *pipeline.localShadowCaster(),
      .cascadeViewProjections = {cascadeVp, cascadeVp, cascadeVp, cascadeVp},
      .tileSize = view.directionalCascadeTileSize,
      .maskPipelinesByDrawItem = view.maskShadowPipelinesByDrawItem,
  };

  // Instanced render via SceneRenderPipeline::recordLiveView():
  std::vector<std::uint8_t> instPixels;
  {
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = pipeline.recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *camBuf.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = repeatedItems,
            .shadowCasterDrawItems = repeatedItems,
            .finalColorState = ResourceState::TransferSource,
            .directionalCascades = &csm,
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    CHECK(view.instanceBuffer != nullptr);
    CHECK(view.instanceCapacity >= 1024U);
    // 3x opaque + 3x mask -> 2 main draws; 4 cascades x (1 opaque + 1 mask) -> 8 shadow draws (vs 24).
    CHECK(end.stats.primaryDrawn == 6U);
    CHECK(end.stats.mainPassDrawCalls == 2U);
    CHECK(end.stats.shadowCasterDrawn == 24U);
    CHECK(end.stats.shadowPassDrawCalls == 8U);
    instPixels = readbackTarget(*device, *target.value(), kExtent);
  }

  // Non-instanced reference render via Renderer::drawFrame(..., .instancing = nullptr):
  std::vector<std::uint8_t> refPixels;
  {
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = pipeline.renderer().drawFrame(*cmd.value(), FrameRenderParams{
        .colorTarget = *target.value(),
        .depthTarget = *view.depthTexture,
        .cameraUniformBuffer = *camBuf.value(),
        .drawItems = repeatedItems,
        .finalColorState = ResourceState::TransferSource,
        .hdrColorTarget = *view.hdrColorTarget,
        .fullscreenTriangleVertexBuffer = pipeline.fullscreenTriangleVertexBuffer(),
        .fullscreenTriangleIndexBuffer = pipeline.fullscreenTriangleIndexBuffer(),
        .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
        .outputTransformSampler = pipeline.outputTransformSampler(),
        .shadowMap = pipeline.shadowMap(),
        .shadowMapSampler = pipeline.shadowMapSampler(),
        .shadowCastPipeline = pipeline.shadowCastPipeline(),
        .shadowLightSpaceBuffer = pipeline.shadowLightSpaceBuffer(),
        .shadowCasterDrawItems = repeatedItems,
        .cameraWorldPosition = prepared.unjitteredCamera.worldPosition,
        .directionalCascades = &csm,
        .instancing = nullptr,
    });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    CHECK(end.stats.mainPassDrawCalls == 6U);
    CHECK(end.stats.shadowPassDrawCalls == 24U);
    refPixels = readbackTarget(*device, *target.value(), kExtent);
  }

  REQUIRE(refPixels.size() == instPixels.size());
  int maxChannelDiff = 0;
  for (std::size_t i = 0; i < refPixels.size(); ++i) {
    maxChannelDiff = std::max(maxChannelDiff, std::abs(static_cast<int>(refPixels[i]) - static_cast<int>(instPixels[i])));
  }
  CHECK(maxChannelDiff <= 1);

  view.retire();
  pipeline.shutdown();
  REQUIRE(device->waitIdle().isOk());
}

TEST_CASE("Deferred OpaqueRecords hardware GPU instancing matches single-draw pixels via SceneRenderPipeline",
          "[vulkan_backend][gpu][instancing][deferred]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Deferred Instancing Parity GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  std::unique_ptr<Device> device = std::move(deviceRes.value());

  RenderPipelineShaderSet shaders{};
  for (const auto& entry : manifest.entries) {
    shaders.artifacts[entry.id] = {manifest.rootDirectory / entry.vertexSpirv,
                                   manifest.rootDirectory / entry.fragmentSpirv};
  }
  const auto loadPair = [&](const char* id, const VertexInputLayout& layout) -> ShaderPairBlob {
    return {layout, readSpirv(*manifest.resolveVertexSpirv(id)), readSpirv(*manifest.resolveFragmentSpirv(id))};
  };
  shaders.pbrDirectLitNormalMap = loadPair("pbr_direct_lit_normal_map", pbrNormalMapLayout());
  shaders.unlitTextured = loadPair("textured_quad", unlitUvLayout());
  shaders.shadowCast = loadPair("shadow_cast", shadowPosLayout());
  shaders.outputTransformUnorm = loadPair("output_transform_unorm", fullscreenLayout());
  shaders.outputTransformSrgb = loadPair("output_transform_srgb", fullscreenLayout());
  shaders.cameraUniformBufferBytes = kCameraUniformBytes;

  auto pipelineRes = SceneRenderPipeline::create(*device, std::move(shaders), false);
  REQUIRE(pipelineRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipelineRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  constexpr Extent2D kExtent{256, 256};
  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExtent, false, std::nullopt, false);
  auto offscreen = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());
  auto matSampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
  REQUIRE(matSampler.isOk());

  std::array<std::uint8_t, 64> albedoBytes{};
  std::array<std::uint8_t, 64> normalBytes{};
  std::array<std::uint8_t, 64> emissiveBytes{};
  for (std::size_t i = 0; i < 16; ++i) {
    const bool checker = ((i / 4) + (i % 4)) % 2 == 0;
    albedoBytes[i * 4 + 0] = checker ? 210 : 85;
    albedoBytes[i * 4 + 1] = checker ? 135 : 190;
    albedoBytes[i * 4 + 2] = checker ? 75 : 215;
    albedoBytes[i * 4 + 3] = 255;
    normalBytes[i * 4 + 0] = 160;
    normalBytes[i * 4 + 1] = 150;
    normalBytes[i * 4 + 2] = 248;
    normalBytes[i * 4 + 3] = 255;
    emissiveBytes[i * 4 + 0] = 255;
    emissiveBytes[i * 4 + 1] = 255;
    emissiveBytes[i * 4 + 2] = 255;
    emissiveBytes[i * 4 + 3] = 255;
  }
  auto albedoTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, albedoBytes);
  auto normalTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Unorm, normalBytes);
  auto emissiveTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, emissiveBytes);

  auto basePipe = device->createPipeline({
      .vertexShader = {pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                       pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
      .fragmentShader = {pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                         pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
      .vertexInputLayout = pbrNormalMapLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 128,
      .sampledTextureBindingCount = 4,
  });
  REQUIRE(basePipe.isOk());
  Material opaqueMat(std::move(basePipe.value()), MaterialPushConstantLayout::PbrDirectLit, albedoTex.get(),
                     matSampler.value().get(), {1, 1, 1, 1}, 0.25f, 0.45f, MaterialEnvironmentBinding::None,
                     normalTex.get(), 0, 0, {0, 0, 0}, 0, 0, 0, {0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f,
                     emissiveTex.get());

  Mesh mesh = createBoxMesh(*device);
  auto camBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(camBuf.isOk());
  const auto viewMat = makeTranslation(0.0f, -1.5f, -8.0f);
  const auto projMat = makePerspective(0.95f, 1.0f, 0.2f, 40.0f);
  const auto worldCam = makeTranslation(0.0f, 1.5f, 8.0f);
  const auto lightView = makeTranslation(0.0f, 0.0f, -10.0f);
  const auto lightProj = makeOrtho(8.0f, 8.0f, 1.0f, 25.0f);
  writeCameraAndLightUniform(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), viewMat, projMat, lightView, lightProj);

  std::vector<DrawItem> items{
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(-2.6f, 0.2f, -1.0f, 0.2f, 0.4f, 1.4f, 0.7f, 1.1f)},
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(-0.9f, 0.4f, -0.5f, -0.3f, 0.8f, 0.8f, 1.5f, 0.9f)},
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(0.9f, 0.1f, -1.5f, 0.4f, -0.6f, 1.2f, 1.1f, 0.6f)},
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(2.6f, 0.3f, -0.8f, -0.2f, -0.5f, -1.1f, 1.2f, 1.0f)},
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(-1.5f, 1.9f, -2.2f, 0.5f, 0.2f, 1.6f, 0.6f, 1.3f)},
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(1.6f, 1.8f, -2.0f, -0.4f, 0.7f, 0.7f, 1.4f, 1.2f)},
  };

  const PreparedLiveView prepared = pipeline.prepareLiveView(
      view,
      atlantis::renderer::LiveViewPrepareInput{
          .extent = kExtent,
          .targetFormat = Format::Rgba8Unorm,
          .renderPathRequest = atlantis::renderer::RenderPath::Deferred,
          .camera = {.view = viewMat, .projection = projMat, .worldMatrix = worldCam, .worldPosition = {0.0f, 1.5f, 8.0f}},
          .hasDirectionalLight = true,
          .drawItems = items,
          .materialsAddedThisFrame = true,
          .sceneGeneration = 1,
          .enableDeferredPath = true,
      });
  REQUIRE(prepared.deferredActive);
  REQUIRE(view.deferredLive.resolve != nullptr);

  // 1) Instanced Deferred OpaqueRecords via SceneRenderPipeline::recordLiveView():
  std::vector<std::uint8_t> instPixels;
  {
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = pipeline.recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *camBuf.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = items,
            .shadowCasterDrawItems = items,
            .finalColorState = ResourceState::TransferSource,
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    CHECK(end.stats.primaryDrawn == 6U);
    CHECK(end.stats.mainPassDrawCalls == 1U);
    CHECK(end.stats.shadowPassDrawCalls == 1U);
    instPixels = readbackTarget(*device, *target.value(), kExtent);
  }

  // 2) Non-instanced Deferred OpaqueRecords reference via Renderer::drawFrame(..., .instancing = nullptr):
  std::array<atlantis::rhi::HdrColorTarget*, 3> records{
      view.deferredLive.records[0].get(),
      view.deferredLive.records[1].get(),
      view.deferredLive.records[2].get(),
  };
  const atlantis::renderer::DeferredFrameInput deferredRef{
      records, *view.deferredLive.resolve, *view.deferredLive.sampler, prepared.deferredConstants,
      view.deferredLive.blend.get(), view.deferredLive.copy.get(), true};
  std::vector<std::uint8_t> refPixels;
  {
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = pipeline.renderer().drawFrame(*cmd.value(), FrameRenderParams{
        .colorTarget = *target.value(),
        .depthTarget = *view.depthTexture,
        .cameraUniformBuffer = *camBuf.value(),
        .drawItems = items,
        .finalColorState = ResourceState::TransferSource,
        .hdrColorTarget = *view.hdrColorTarget,
        .fullscreenTriangleVertexBuffer = pipeline.fullscreenTriangleVertexBuffer(),
        .fullscreenTriangleIndexBuffer = pipeline.fullscreenTriangleIndexBuffer(),
        .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
        .outputTransformSampler = pipeline.outputTransformSampler(),
        .shadowMap = pipeline.shadowMap(),
        .shadowMapSampler = pipeline.shadowMapSampler(),
        .shadowCastPipeline = pipeline.shadowCastPipeline(),
        .shadowLightSpaceBuffer = pipeline.shadowLightSpaceBuffer(),
        .shadowCasterDrawItems = items,
        .cameraWorldPosition = prepared.unjitteredCamera.worldPosition,
        .deferred = &deferredRef,
        .instancing = nullptr,
    });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    CHECK(end.stats.primaryDrawn == 6U);
    CHECK(end.stats.mainPassDrawCalls == 6U);
    CHECK(end.stats.shadowPassDrawCalls == 6U);
    refPixels = readbackTarget(*device, *target.value(), kExtent);
  }

  REQUIRE(refPixels.size() == instPixels.size());
  int maxChannelDiff = 0;
  std::size_t nonBgPixels = 0;
  for (std::size_t i = 0; i < refPixels.size(); i += 4) {
    if (refPixels[i] > 40 || refPixels[i + 1] > 40 || refPixels[i + 2] > 40) ++nonBgPixels;
    for (std::size_t c = 0; c < 4; ++c) {
      maxChannelDiff = std::max(maxChannelDiff,
                                std::abs(static_cast<int>(refPixels[i + c]) - static_cast<int>(instPixels[i + c])));
    }
  }
  CHECK(nonBgPixels > 2000U);
  CHECK(maxChannelDiff <= 1);

  view.retire();
  pipeline.shutdown();
  REQUIRE(device->waitIdle().isOk());
}

TEST_CASE("Spec 0261: Additive blend commutativity and transparent hardware instancing match Forward and DeferredBlend pixels",
          "[vulkan_backend][gpu][instancing][transparency][spec0261]") {
  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Transparent Instancing GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  std::unique_ptr<Device> device = std::move(deviceRes.value());

  RenderPipelineShaderSet shaders{};
  for (const auto& entry : manifest.entries) {
    shaders.artifacts[entry.id] = {manifest.rootDirectory / entry.vertexSpirv,
                                   manifest.rootDirectory / entry.fragmentSpirv};
  }
  const auto loadPair = [&](const char* id, const VertexInputLayout& layout) -> ShaderPairBlob {
    return {layout, readSpirv(*manifest.resolveVertexSpirv(id)), readSpirv(*manifest.resolveFragmentSpirv(id))};
  };
  shaders.pbrDirectLitNormalMap = loadPair("pbr_direct_lit_normal_map", pbrNormalMapLayout());
  shaders.unlitTextured = loadPair("textured_quad", unlitUvLayout());
  shaders.shadowCast = loadPair("shadow_cast", shadowPosLayout());
  shaders.outputTransformUnorm = loadPair("output_transform_unorm", fullscreenLayout());
  shaders.outputTransformSrgb = loadPair("output_transform_srgb", fullscreenLayout());
  shaders.cameraUniformBufferBytes = kCameraUniformBytes;

  auto pipelineRes = SceneRenderPipeline::create(*device, std::move(shaders), false);
  REQUIRE(pipelineRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipelineRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  constexpr Extent2D kExtent{256, 256};
  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExtent, false, std::nullopt, false);
  auto offscreen = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());
  auto matSampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
  REQUIRE(matSampler.isOk());

  std::array<std::uint8_t, 64> whiteBytes{};
  std::array<std::uint8_t, 64> flatNormalBytes{};
  for (std::size_t i = 0; i < 16; ++i) {
    whiteBytes[i * 4 + 0] = 255;
    whiteBytes[i * 4 + 1] = 255;
    whiteBytes[i * 4 + 2] = 255;
    whiteBytes[i * 4 + 3] = 255;
    flatNormalBytes[i * 4 + 0] = 128;
    flatNormalBytes[i * 4 + 1] = 128;
    flatNormalBytes[i * 4 + 2] = 255;
    flatNormalBytes[i * 4 + 3] = 255;
  }
  auto whiteTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Srgb, whiteBytes);
  auto flatNormalTex = uploadTexture4x4(*device, SampledTextureFormat::Rgba8Unorm, flatNormalBytes);

  const auto makePbrMat = [&](MaterialAlphaMode mode, std::array<float, 4> baseColor,
                              std::array<float, 3> emissive) -> Material {
    const bool isBlend = mode == MaterialAlphaMode::Blend;
    const bool isAdditive = mode == MaterialAlphaMode::Additive;
    std::vector<atlantis::rhi::SpecializationConstant> spec;
    if (isBlend) spec.push_back({.constantId = 1U, .value = 1U});
    auto pipe = device->createPipeline({
        .vertexShader = {pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                         pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
        .fragmentShader = {pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                           pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
        .vertexInputLayout = pbrNormalMapLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 4,
        .depthWriteEnabled = !(isBlend || isAdditive),
        .colorBlendMode = isBlend      ? atlantis::rhi::ColorBlendMode::PremultipliedAlpha
                          : isAdditive ? atlantis::rhi::ColorBlendMode::Additive
                                       : atlantis::rhi::ColorBlendMode::Disabled,
        .cullMode = isBlend ? atlantis::rhi::CullMode::Back : atlantis::rhi::CullMode::None,
        .fragmentSpecializationConstants = spec,
    });
    REQUIRE(pipe.isOk());
    return Material(std::move(pipe.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(),
                    matSampler.value().get(), baseColor, 0.0f, 0.6f, MaterialEnvironmentBinding::None,
                    flatNormalTex.get(), 0, 0, {0, 0, 0}, 0, 0, 0, emissive, mode, 0.0f, whiteTex.get());
  };

  Material opaqueMat = makePbrMat(MaterialAlphaMode::Opaque, {0.25f, 0.28f, 0.35f, 1.0f}, {0, 0, 0});
  Material blendMatA = makePbrMat(MaterialAlphaMode::Blend, {0.15f, 0.55f, 0.90f, 0.45f}, {0.1f, 0.2f, 0.3f});
  Material blendMatB = makePbrMat(MaterialAlphaMode::Blend, {0.85f, 0.30f, 0.20f, 0.50f}, {0.2f, 0.1f, 0.05f});
  Material addMatOrange = makePbrMat(MaterialAlphaMode::Additive, {0.0f, 0.0f, 0.0f, 0.75f}, {1.6f, 0.65f, 0.10f});
  Material addMatCyan = makePbrMat(MaterialAlphaMode::Additive, {0.0f, 0.0f, 0.0f, 0.75f}, {0.10f, 1.10f, 1.70f});

  Mesh mesh = createBoxMesh(*device);
  auto camBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(camBuf.isOk());
  const auto viewMat = makeTranslation(0.0f, -1.5f, -8.0f);
  const auto projMat = makePerspective(0.95f, 1.0f, 0.2f, 40.0f);
  const auto worldCam = makeTranslation(0.0f, 1.5f, 8.0f);
  const auto lightView = makeTranslation(0.0f, 0.0f, -10.0f);
  const auto lightProj = makeOrtho(8.0f, 8.0f, 1.0f, 25.0f);
  writeCameraAndLightUniform(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), viewMat, projMat, lightView, lightProj);

  // 1) Zero-overhead check: unique opaque + unique Blend + unique Additive allocates 0 B and 0 instanced pipelines.
  {
    std::vector<DrawItem> uniqueItems{
        {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(-1.5f, 0.8f, -2.0f, 0, 0, 1, 1, 1)},
        {.mesh = &mesh, .material = &blendMatA, .objectToWorld = makeTrs(0.0f, 0.8f, -1.0f, 0, 0, 1, 1, 1)},
        {.mesh = &mesh, .material = &addMatOrange, .objectToWorld = makeTrs(1.5f, 0.8f, 0.0f, 0, 0, 1, 1, 1)},
    };
    const PreparedLiveView prepared = pipeline.prepareLiveView(
        view,
        atlantis::renderer::LiveViewPrepareInput{
            .extent = kExtent,
            .targetFormat = Format::Rgba8Unorm,
            .renderPathRequest = atlantis::renderer::RenderPath::Forward,
            .camera = {.view = viewMat, .projection = projMat, .worldMatrix = worldCam, .worldPosition = {0.0f, 1.5f, 8.0f}},
            .hasDirectionalLight = true,
            .drawItems = uniqueItems,
            .sceneGeneration = 1,
        });
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = pipeline.recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *camBuf.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = uniqueItems,
            .shadowCasterDrawItems = uniqueItems,
            .finalColorState = ResourceState::TransferSource,
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    CHECK(end.stats.mainPassDrawCalls == 3U);
    CHECK(end.stats.shadowPassDrawCalls == 1U);
    CHECK(view.instanceBuffer == nullptr);
    CHECK(view.instancedMaterialPipelines.empty());
  }

  // 2) Additive commutativity & double-sided (CullMode::None) check:
  //    Overlapping orange (front-facing) + cyan (rotated 180 deg around Y -> back-facing!) sum identically in either order.
  {
    const auto renderAdditiveOrder = [&](std::span<const DrawItem> orderItems) {
      auto target = offscreen.value()->acquireTarget();
      REQUIRE(target.isOk());
      auto cmd = device->createCommandList();
      REQUIRE(cmd.isOk());
      static_cast<void>(pipeline.renderer().drawFrame(*cmd.value(), FrameRenderParams{
          .colorTarget = *target.value(),
          .depthTarget = *view.depthTexture,
          .cameraUniformBuffer = *camBuf.value(),
          .drawItems = orderItems,
          .finalColorState = ResourceState::TransferSource,
          .hdrColorTarget = *view.hdrColorTarget,
          .fullscreenTriangleVertexBuffer = pipeline.fullscreenTriangleVertexBuffer(),
          .fullscreenTriangleIndexBuffer = pipeline.fullscreenTriangleIndexBuffer(),
          .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
          .outputTransformSampler = pipeline.outputTransformSampler(),
          .shadowMap = pipeline.shadowMap(),
          .shadowMapSampler = pipeline.shadowMapSampler(),
          .shadowCastPipeline = pipeline.shadowCastPipeline(),
          .shadowLightSpaceBuffer = pipeline.shadowLightSpaceBuffer(),
          .shadowCasterDrawItems = {},
          .cameraWorldPosition = std::array<float, 3>{0.0f, 1.5f, 8.0f},
      }));
      REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
      return readbackTarget(*device, *target.value(), kExtent);
    };
    const DrawItem itemOrange{.mesh = &mesh, .material = &addMatOrange, .objectToWorld = makeTrs(0.0f, 1.2f, 0.5f, 0.0f, 0.0f, 2.0f, 2.0f, 0.2f)};
    const DrawItem itemCyanFlipped{.mesh = &mesh, .material = &addMatCyan, .objectToWorld = makeTrs(0.0f, 1.2f, 1.0f, 0.0f, 3.14159265f, 2.0f, 2.0f, 0.2f)};
    const std::array<DrawItem, 1> onlyOrange{itemOrange};
    const std::array<DrawItem, 1> onlyCyan{itemCyanFlipped};
    const std::array<DrawItem, 2> orangeThenCyan{itemOrange, itemCyanFlipped};
    const std::array<DrawItem, 2> cyanThenOrange{itemCyanFlipped, itemOrange};
    const auto pxOrange = renderAdditiveOrder(onlyOrange);
    const auto pxCyan = renderAdditiveOrder(onlyCyan);
    const auto pxAB = renderAdditiveOrder(orangeThenCyan);
    const auto pxBA = renderAdditiveOrder(cyanThenOrange);

    int maxOrderDiff = 0;
    for (std::size_t i = 0; i < pxAB.size(); ++i) {
      maxOrderDiff = std::max(maxOrderDiff, std::abs(static_cast<int>(pxAB[i]) - static_cast<int>(pxBA[i])));
    }
    CHECK(maxOrderDiff <= 1);
    // Centre pixel must have strong orange contribution (R), strong flipped-cyan contribution (B), and combined R+B!
    const std::size_t center = (128U * 256U + 128U) * 4U;
    CHECK(pxOrange[center + 0] > 140U);
    CHECK(pxCyan[center + 2] > 140U);  // confirms CullMode::None renders back-facing flipped quad
    CHECK(pxAB[center + 0] >= pxOrange[center + 0]);
    CHECK(pxAB[center + 2] >= pxCyan[center + 2]);
  }

  // 3) Forward & DeferredBlend transparent hardware instancing parity & draw-call collapse:
  //    2 Opaque + 4 Blend (2 contiguous BlendA far, 1 BlendB middle, 1 BlendA near) + 6 interleaved Additive (3 orange + 3 cyan).
  //    Expected main draws: 12 single-draw -> 6 instanced (1 Opaque(2) + 1 BlendA(2) + 1 BlendB + 1 BlendA + 1 AddOrange(3) + 1 AddCyan(3)).
  std::vector<DrawItem> mixedItems{
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(-1.6f, 0.4f, -3.5f, 0.1f, 0.3f, 1.5f, 1.2f, 1.0f)},
      {.mesh = &mesh, .material = &addMatOrange, .objectToWorld = makeTrs(-2.0f, 1.3f, 0.2f, 0.2f, 0.4f, 0.9f, 1.3f, 0.8f)},
      {.mesh = &mesh, .material = &blendMatA, .objectToWorld = makeTrs(-0.4f, 0.8f, 1.8f, 0.0f, 0.2f, 1.1f, 1.1f, 0.6f)},  // near singleton
      {.mesh = &mesh, .material = &addMatCyan, .objectToWorld = makeTrs(-0.8f, 1.6f, -0.4f, -0.3f, 0.5f, 1.2f, 0.7f, 0.9f)},
      {.mesh = &mesh, .material = &opaqueMat, .objectToWorld = makeTrs(1.6f, 0.4f, -3.5f, -0.1f, -0.3f, 1.5f, 1.2f, 1.0f)},
      {.mesh = &mesh, .material = &blendMatA, .objectToWorld = makeTrs(-1.2f, 0.9f, -2.2f, 0.1f, -0.2f, 1.2f, 1.0f, 0.6f)},  // far run[0]
      {.mesh = &mesh, .material = &addMatOrange, .objectToWorld = makeTrs(0.7f, 1.4f, 0.6f, 0.4f, -0.3f, 0.8f, 1.1f, 0.7f)},
      {.mesh = &mesh, .material = &blendMatB, .objectToWorld = makeTrs(0.2f, 1.0f, -0.2f, -0.1f, 0.1f, 1.3f, 1.1f, 0.5f)},  // mid separator
      {.mesh = &mesh, .material = &addMatCyan, .objectToWorld = makeTrs(1.8f, 1.1f, 0.4f, 0.2f, 0.9f, 1.0f, 0.8f, 1.1f)},
      {.mesh = &mesh, .material = &blendMatA, .objectToWorld = makeTrs(1.1f, 0.9f, -1.8f, -0.2f, 0.3f, 1.1f, 1.0f, 0.6f)},  // far run[1]
      {.mesh = &mesh, .material = &addMatOrange, .objectToWorld = makeTrs(-0.2f, 2.0f, -0.8f, -0.2f, 0.1f, 1.0f, 0.9f, 0.8f)},
      {.mesh = &mesh, .material = &addMatCyan, .objectToWorld = makeTrs(0.5f, 2.1f, 1.2f, 0.1f, -0.6f, 0.7f, 1.2f, 0.9f)},
  };

  for (const bool useDeferred : {false, true}) {
    const PreparedLiveView prepared = pipeline.prepareLiveView(
        view,
        atlantis::renderer::LiveViewPrepareInput{
            .extent = kExtent,
            .targetFormat = Format::Rgba8Unorm,
            .renderPathRequest = useDeferred ? atlantis::renderer::RenderPath::Deferred
                                             : atlantis::renderer::RenderPath::Forward,
            .camera = {.view = viewMat, .projection = projMat, .worldMatrix = worldCam, .worldPosition = {0.0f, 1.5f, 8.0f}},
            .hasDirectionalLight = true,
            .drawItems = mixedItems,
            .materialsAddedThisFrame = true,
            .sceneGeneration = useDeferred ? 3ULL : 2ULL,
            .enableDeferredPath = useDeferred,
        });
    REQUIRE(prepared.deferredActive == useDeferred);
    if (useDeferred) {
      REQUIRE(view.deferredLive.resolve != nullptr);
      REQUIRE(view.deferredLive.hasBlend);
    }

    std::vector<std::uint8_t> instPixels;
    {
      auto target = offscreen.value()->acquireTarget();
      REQUIRE(target.isOk());
      auto cmd = device->createCommandList();
      REQUIRE(cmd.isOk());
      const auto end = pipeline.recordLiveView(
          view, prepared, *cmd.value(), *target.value(),
          LiveViewRecordBindings{
              .cameraUniformBuffer = *camBuf.value(),
              .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
              .drawItems = mixedItems,
              .shadowCasterDrawItems = mixedItems,
              .finalColorState = ResourceState::TransferSource,
          });
      REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
      CHECK(end.stats.primaryDrawn == 12U);
      CHECK(end.stats.mainPassDrawCalls == 6U);
      CHECK(end.stats.shadowCasterDrawn == 2U);
      CHECK(end.stats.shadowPassDrawCalls == 1U);
      instPixels = readbackTarget(*device, *target.value(), kExtent);
    }

    std::array<atlantis::rhi::HdrColorTarget*, 3> records{};
    std::array<atlantis::rhi::HdrColorTarget*, 4> pool{};
    std::optional<atlantis::renderer::DeferredFrameInput> deferredRef;
    if (useDeferred) {
      records = {view.deferredLive.records[0].get(), view.deferredLive.records[1].get(), view.deferredLive.records[2].get()};
      pool = {records[0], records[1], records[2], view.hdrColorTarget.get()};
      deferredRef.emplace(atlantis::renderer::DeferredFrameInput{
          records, *view.deferredLive.resolve, *view.deferredLive.sampler, prepared.deferredConstants,
          view.deferredLive.hasBlend ? view.hdrColorTarget.get() : nullptr, view.deferredLive.copy.get(), true});
    }
    std::vector<std::uint8_t> refPixels;
    {
      auto target = offscreen.value()->acquireTarget();
      REQUIRE(target.isOk());
      auto cmd = device->createCommandList();
      REQUIRE(cmd.isOk());
      const auto end = pipeline.renderer().drawFrame(*cmd.value(), FrameRenderParams{
          .colorTarget = *target.value(),
          .depthTarget = *view.depthTexture,
          .cameraUniformBuffer = *camBuf.value(),
          .drawItems = mixedItems,
          .finalColorState = ResourceState::TransferSource,
          .hdrColorTarget = *view.hdrColorTarget,
          .fullscreenTriangleVertexBuffer = pipeline.fullscreenTriangleVertexBuffer(),
          .fullscreenTriangleIndexBuffer = pipeline.fullscreenTriangleIndexBuffer(),
          .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
          .outputTransformSampler = pipeline.outputTransformSampler(),
          .shadowMap = pipeline.shadowMap(),
          .shadowMapSampler = pipeline.shadowMapSampler(),
          .shadowCastPipeline = pipeline.shadowCastPipeline(),
          .shadowLightSpaceBuffer = pipeline.shadowLightSpaceBuffer(),
          .shadowCasterDrawItems = mixedItems,
          .cameraWorldPosition = prepared.unjitteredCamera.worldPosition,
          .deferred = deferredRef ? &*deferredRef : nullptr,
          .instancing = nullptr,
          .transientHdrPool = useDeferred ? std::span<atlantis::rhi::HdrColorTarget* const>{pool}
                                          : std::span<atlantis::rhi::HdrColorTarget* const>{},
      });
      REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
      CHECK(end.stats.primaryDrawn == 12U);
      CHECK(end.stats.mainPassDrawCalls == 12U);
      CHECK(end.stats.shadowCasterDrawn == 2U);
      CHECK(end.stats.shadowPassDrawCalls == 2U);
      refPixels = readbackTarget(*device, *target.value(), kExtent);
    }

    REQUIRE(refPixels.size() == instPixels.size());
    int maxDiff = 0;
    std::size_t nonBg = 0;
    for (std::size_t i = 0; i < refPixels.size(); i += 4) {
      if (refPixels[i] > 40 || refPixels[i + 1] > 40 || refPixels[i + 2] > 40) ++nonBg;
      for (std::size_t c = 0; c < 4; ++c) {
        maxDiff = std::max(maxDiff, std::abs(static_cast<int>(refPixels[i + c]) - static_cast<int>(instPixels[i + c])));
      }
    }
    CHECK(nonBg > 3000U);
    CHECK(maxDiff <= 1);
  }

  view.retire();
  pipeline.shutdown();
  REQUIRE(device->waitIdle().isOk());
}
