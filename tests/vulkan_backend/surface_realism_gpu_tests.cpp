// Spec 0360 / ADR 0394: headless real-GPU verification of metric variable-penumbra PCSS soft shadows,
// two-sided backlit foliage SSS, and analytical water raindrop ripples under Fatal VVL.

#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/renderer/water_surfaces.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/render_target.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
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
#include <span>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using atlantis::renderer::DirectionalShadowCascadeInput;
using atlantis::renderer::DrawItem;
using atlantis::renderer::LiveViewPrepareInput;
using atlantis::renderer::LiveViewRecordBindings;
using atlantis::renderer::Material;
using atlantis::renderer::MaterialAlphaMode;
using atlantis::renderer::MaterialEnvironmentBinding;
using atlantis::renderer::MaterialPushConstantLayout;
using atlantis::renderer::Mesh;
using atlantis::renderer::RenderPath;
using atlantis::renderer::RenderPipelineShaderSet;
using atlantis::renderer::SceneRenderPipeline;
using atlantis::renderer::SceneRenderView;
using atlantis::renderer::ShaderPairBlob;
using atlantis::renderer::ViewEffectsSettings;
using atlantis::renderer::WaterSurfaceGpuRecord;
using atlantis::renderer::WaterSurfacePushConstants;
using atlantis::renderer::WaterSurfacesInput;
using atlantis::rhi::AddressMode;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::ColorBlendMode;
using atlantis::rhi::CullMode;
using atlantis::rhi::DepthFormat;
using atlantis::rhi::Device;
using atlantis::rhi::Extent2D;
using atlantis::rhi::Filter;
using atlantis::rhi::Format;
using atlantis::rhi::HdrFormat;
using atlantis::rhi::IndexType;
using atlantis::rhi::ResourceState;
using atlantis::rhi::SampledTexture;
using atlantis::rhi::SampledTextureDimension;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::SampledTextureUploadRegion;
using atlantis::rhi::SpecializationConstant;
using atlantis::rhi::VertexAttributeFormat;
using atlantis::rhi::VertexInputLayout;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformCascadeOffset = 13328;
constexpr std::size_t kCameraUniformSkyOffset = 14704;
constexpr std::size_t kCameraUniformBytes = 14816;

struct CascadeTailGpu {
  std::array<std::array<float, 16>, 4> viewProjection{};
  float splits[4] = {40.0f, 80.0f, 120.0f, 160.0f};
  float texelWorldSize[4] = {0.05f, 0.05f, 0.05f, 0.05f};
  float depthSpan[4] = {40.0f, 40.0f, 40.0f, 40.0f};
  float params[4] = {512.0f, 1.0f / 1024.0f, 0.0f, 0.0f};
};
static_assert(sizeof(CascadeTailGpu) == 320);

struct SkyTailGpu {
  float skyParams0[4]{};
  float skyParams1[4]{};
  float skyParams2[4]{};
  float skyParams3[4]{};
  float skyParams4[4]{};
  float cloudParams0[4]{};
  float cloudParams1[4]{};
};
static_assert(sizeof(SkyTailGpu) == 112);

struct PbrVertex {
  float pos[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(sizeof(PbrVertex) == 48);

[[nodiscard]] VertexInputLayout pbrLayout() {
  return {sizeof(PbrVertex),
          {{0, offsetof(PbrVertex, pos), VertexAttributeFormat::Float3},
           {1, offsetof(PbrVertex, uv), VertexAttributeFormat::Float2},
           {2, offsetof(PbrVertex, normal), VertexAttributeFormat::Float3},
           {3, offsetof(PbrVertex, tangent), VertexAttributeFormat::Float4}}};
}

[[nodiscard]] VertexInputLayout shadowPosLayout() {
  return {sizeof(PbrVertex), {{0, offsetof(PbrVertex, pos), VertexAttributeFormat::Float3}}};
}

[[nodiscard]] VertexInputLayout fullscreenLayout() {
  return {sizeof(float) * 2, {{0, 0, VertexAttributeFormat::Float2}}};
}

[[nodiscard]] std::vector<std::uint32_t> readSpirv(const std::filesystem::path& path) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  REQUIRE(in.is_open());
  const auto bytes = in.tellg();
  REQUIRE(bytes > 0);
  in.seekg(0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(bytes) / 4);
  REQUIRE(in.read(reinterpret_cast<char*>(words.data()), bytes).good());
  return words;
}

[[nodiscard]] std::array<float, 16> makeIdentity() {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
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

[[nodiscard]] std::array<float, 16> makeOrtho(float halfW, float halfH, float nearZ, float farZ) {
  return {
      1.0f / halfW, 0.0f, 0.0f, 0.0f,
      0.0f, -1.0f / halfH, 0.0f, 0.0f,
      0.0f, 0.0f, 1.0f / (nearZ - farZ), 0.0f,
      0.0f, 0.0f, nearZ / (nearZ - farZ), 1.0f,
  };
}

[[nodiscard]] std::array<float, 16> mulMat4(const std::array<float, 16>& a, const std::array<float, 16>& b) {
  std::array<float, 16> out{};
  for (int col = 0; col < 4; ++col) {
    for (int row = 0; row < 4; ++row) {
      float sum = 0.0f;
      for (int k = 0; k < 4; ++k) sum += a[k * 4 + row] * b[col * 4 + k];
      out[col * 4 + row] = sum;
    }
  }
  return out;
}

struct CameraRig {
  std::array<float, 16> view{};
  std::array<float, 16> world{};
  std::array<float, 3> position{};
};

[[nodiscard]] CameraRig makeLookAt(std::array<float, 3> eye, std::array<float, 3> target, std::array<float, 3> up) {
  const auto sub = [](std::array<float, 3> a, std::array<float, 3> b) -> std::array<float, 3> {
    return {a[0] - b[0], a[1] - b[1], a[2] - b[2]};
  };
  const auto cross = [](std::array<float, 3> a, std::array<float, 3> b) -> std::array<float, 3> {
    return {a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]};
  };
  const auto dot = [](std::array<float, 3> a, std::array<float, 3> b) -> float {
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
  };
  const auto norm = [&](std::array<float, 3> v) -> std::array<float, 3> {
    const float inv = 1.0f / std::sqrt(dot(v, v));
    return {v[0] * inv, v[1] * inv, v[2] * inv};
  };
  const auto f = norm(sub(target, eye));
  const auto s = norm(cross(f, up));
  const auto u = cross(s, f);
  return {
      .view = {s[0], u[0], -f[0], 0.0f, s[1], u[1], -f[1], 0.0f, s[2], u[2], -f[2], 0.0f,
               -dot(s, eye), -dot(u, eye), dot(f, eye), 1.0f},
      .world = {s[0], s[1], s[2], 0.0f, u[0], u[1], u[2], 0.0f, -f[0], -f[1], -f[2], 0.0f,
                eye[0], eye[1], eye[2], 1.0f},
      .position = eye,
  };
}

[[nodiscard]] std::unique_ptr<SampledTexture> uploadTexture(Device& device, SampledTextureFormat fmt, Extent2D ext,
                                                            std::span<const std::uint8_t> bytes) {
  auto tex = device.createSampledTexture({.extent = ext, .format = fmt, .mipLevelCount = 1});
  REQUIRE(tex.isOk());
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = bytes.size()});
  REQUIRE(staging.isOk());
  std::memcpy(staging.value()->mappedData(), bytes.data(), bytes.size());
  auto dummyTarget = device.createOffscreenTarget({.extent = {4, 4}, .format = Format::Rgba8Unorm});
  REQUIRE(dummyTarget.isOk());
  auto acquired = dummyTarget.value()->acquireTarget();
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
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .sampledTexture = tex.value().get(),
                                    .incomingState = ResourceState::Undefined,
                                    .finalState = ResourceState::ShaderRead}},
                                  *cmd.value());
  REQUIRE(device.submit(std::move(cmd.value()), *acquired.value()).isOk());
  REQUIRE(device.waitIdle().isOk());
  return std::move(tex.value());
}

[[nodiscard]] std::unique_ptr<SampledTexture> uploadZeroCube(Device& device) {
  auto cube = device.createSampledTexture({.extent = {1, 1},
                                           .format = SampledTextureFormat::Rgba8Unorm,
                                           .dimension = SampledTextureDimension::TextureCube,
                                           .mipLevelCount = 1});
  REQUIRE(cube.isOk());
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = 24u});
  REQUIRE(staging.isOk());
  std::memset(staging.value()->mappedData(), 0, 24u);
  auto dummy = device.createOffscreenTarget({.extent = {4, 4}, .format = Format::Rgba8Unorm});
  REQUIRE(dummy.isOk());
  auto acquired = dummy.value()->acquireTarget();
  REQUIRE(acquired.isOk());
  auto cmd = device.createCommandList();
  REQUIRE(cmd.isOk());
  std::array<SampledTextureUploadRegion, 6> regions{};
  for (std::uint32_t f = 0; f < 6; ++f) {
    regions[f] = {.bufferOffsetBytes = f * 4u, .mipLevel = 0u, .arrayLayer = f, .extent = {1, 1}};
  }
  atlantis::render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("cube");
  const auto pass = builder.declarePass("upload");
  builder.writes(pass, res, ResourceState::TransferDestination);
  builder.setExecute(pass, [&](atlantis::rhi::CommandList& c) {
    c.copyBufferToTexture(*staging.value(), *cube.value(), regions);
  });
  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .sampledTexture = cube.value().get(),
                                    .incomingState = ResourceState::Undefined,
                                    .finalState = ResourceState::ShaderRead}},
                                  *cmd.value());
  REQUIRE(device.submit(std::move(cmd.value()), *acquired.value()).isOk());
  REQUIRE(device.waitIdle().isOk());
  return std::move(cube.value());
}

[[nodiscard]] Mesh createHorizontalQuad(Device& device, float x0, float x1, float z0, float z1, float y) {
  const std::array<PbrVertex, 4> verts = {{
      {{x0, y, z0}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{x0, y, z1}, {0.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{x1, y, z1}, {1.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{x1, y, z0}, {1.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> idx = {0, 1, 2, 0, 2, 3};
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
  auto ib = device.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(idx)});
  REQUIRE(vb.isOk());
  REQUIRE(ib.isOk());
  std::memcpy(vb.value()->mappedData(), verts.data(), sizeof(verts));
  std::memcpy(ib.value()->mappedData(), idx.data(), sizeof(idx));
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6u,
              std::array<float, 3>{0.5f * (x0 + x1), y, 0.5f * (z0 + z1)},
              atlantis::renderer::MeshLocalBounds{{x0, y - 0.1f, z0}, {x1, y + 0.1f, z1}});
}

[[nodiscard]] Mesh createVerticalQuadPlusZ(Device& device, float x0, float x1, float y0, float y1, float z) {
  const std::array<PbrVertex, 4> verts = {{
      {{x0, y0, z}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{x1, y0, z}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{x1, y1, z}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{x0, y1, z}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> idx = {0, 1, 2, 0, 2, 3};
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
  auto ib = device.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(idx)});
  REQUIRE(vb.isOk());
  REQUIRE(ib.isOk());
  std::memcpy(vb.value()->mappedData(), verts.data(), sizeof(verts));
  std::memcpy(ib.value()->mappedData(), idx.data(), sizeof(idx));
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6u,
              std::array<float, 3>{0.5f * (x0 + x1), 0.5f * (y0 + y1), z},
              atlantis::renderer::MeshLocalBounds{{x0, y0, z - 0.1f}, {x1, y1, z + 0.1f}});
}

void writeCameraUniform(atlantis::rhi::Buffer& buf, atlantis::rhi::Buffer& shadowBuf, const CameraRig& cam,
                        const std::array<float, 16>& proj, const std::array<float, 16>& lightView,
                        const std::array<float, 16>& lightProj, std::array<float, 3> sunDir,
                        std::array<float, 3> sunColor, float sunIntensity, float shadowPcf,
                        std::uint32_t cascadeCount, const CascadeTailGpu& cascadeTail, const SkyTailGpu& sky) {
  std::vector<std::byte> bytes(kCameraUniformBytes, std::byte{0});
  const auto writeAt = [&](std::size_t off, const void* src, std::size_t len) {
    std::memcpy(bytes.data() + off, src, len);
  };
  writeAt(0, cam.view.data(), 64);
  writeAt(64, proj.data(), 64);
  const std::uint32_t counts[4] = {1u, 0u, 0u, cascadeCount};
  writeAt(128, counts, sizeof(counts));
  const float dirLight[8] = {sunDir[0], sunDir[1], sunDir[2], shadowPcf,
                             sunColor[0], sunColor[1], sunColor[2], sunIntensity};
  writeAt(144, dirLight, sizeof(dirLight));
  writeAt(2224, cam.position.data(), 12);
  writeAt(2384, lightView.data(), 64);
  writeAt(2448, lightProj.data(), 64);
  writeAt(kCameraUniformCascadeOffset, &cascadeTail, sizeof(cascadeTail));
  writeAt(kCameraUniformSkyOffset, &sky, sizeof(sky));
  std::memcpy(buf.mappedData(), bytes.data(), bytes.size());
  std::memcpy(shadowBuf.mappedData(), lightView.data(), 64);
  std::memcpy(static_cast<std::byte*>(shadowBuf.mappedData()) + 64, lightProj.data(), 64);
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
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .target = &target,
                                    .incomingState = ResourceState::TransferSource}},
                                  *cmd.value());
  REQUIRE(device.submit(std::move(cmd.value()), target).isOk());
  REQUIRE(device.waitIdle().isOk());
  std::vector<std::uint8_t> pixels(bytes);
  std::memcpy(pixels.data(), readback.value()->mappedData(), bytes);
  return pixels;
}

[[nodiscard]] std::array<float, 3> averageRgb(const std::vector<std::uint8_t>& rgba, Extent2D ext,
                                              std::uint32_t x0, std::uint32_t y0, std::uint32_t x1, std::uint32_t y1) {
  double r = 0.0, g = 0.0, b = 0.0;
  std::uint32_t count = 0u;
  for (std::uint32_t y = y0; y < y1; ++y) {
    for (std::uint32_t x = x0; x < x1; ++x) {
      const std::size_t off = (static_cast<std::size_t>(y) * ext.width + x) * 4U;
      r += rgba[off];
      g += rgba[off + 1];
      b += rgba[off + 2];
      ++count;
    }
  }
  const double inv = count > 0u ? (1.0 / static_cast<double>(count)) : 0.0;
  return {static_cast<float>(r * inv), static_cast<float>(g * inv), static_cast<float>(b * inv)};
}

}  // namespace

TEST_CASE("Spec 0360: PCSS variable-penumbra shadows, backlit foliage SSS & animated water rain ripples under Fatal VVL",
          "[vulkan_backend][gpu][surface_realism][spec0360]") {
  constexpr Extent2D kExtent{128, 128};

  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Surface Realism GPU Test", .enableValidationLayers = true});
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
  shaders.pbrDirectLitNormalMap = loadPair("pbr_direct_lit_normal_map", pbrLayout());
  shaders.sky = loadPair("sky", fullscreenLayout());
  shaders.shadowCast = loadPair("shadow_cast", shadowPosLayout());
  shaders.outputTransformUnorm = loadPair("output_transform_unorm", fullscreenLayout());
  shaders.outputTransformSrgb = loadPair("output_transform_srgb", fullscreenLayout());
  shaders.cameraUniformBufferBytes = kCameraUniformBytes;

  auto pipeRes = SceneRenderPipeline::create(*device, std::move(shaders), false);
  REQUIRE(pipeRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipeRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  auto offscreenRes = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreenRes.isOk());

  const std::array<std::uint8_t, 4> whitePx{255, 255, 255, 255};
  const std::array<std::uint8_t, 4> flatNormalPx{128, 128, 255, 255};
  const std::array<std::uint8_t, 4> neutralFlowPx{128, 128, 0, 255};
  auto whiteSrgb = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, whitePx);
  auto flatNormal = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, flatNormalPx);
  auto neutralFlow = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, neutralFlowPx);
  auto fallbackCube = uploadZeroCube(*device);
  auto linearClamp = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  auto repeatLinear = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
  auto nearestClamp = device->createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE((linearClamp.isOk() && repeatLinear.isOk() && nearestClamp.isOk()));

  const auto pbrVs = readSpirv(*manifest.resolveVertexSpirv("pbr_direct_lit_normal_map"));
  const auto pbrFs = readSpirv(*manifest.resolveFragmentSpirv("pbr_direct_lit_normal_map"));
  const auto makeMat = [&](std::array<float, 4> albedo, bool doubleSidedFoliage) -> Material {
    auto p = device->createPipeline({
        .vertexShader = {pbrVs.data(), pbrVs.size()},
        .fragmentShader = {pbrFs.data(), pbrFs.size()},
        .vertexInputLayout = pbrLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128u,
        .sampledTextureBindingCount = 4u,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = true,
        .depthWriteEnabled = true,
        .cullMode = doubleSidedFoliage ? CullMode::None : CullMode::Back,
    });
    REQUIRE(p.isOk());
    return Material(std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, whiteSrgb.get(),
                    linearClamp.value().get(), albedo, 0.0f, 0.88f, MaterialEnvironmentBinding::None, flatNormal.get(),
                    0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f, std::array<float, 3>{0, 0, 0},
                    doubleSidedFoliage ? MaterialAlphaMode::Mask : MaterialAlphaMode::Opaque,
                    doubleSidedFoliage ? 0.5f : 0.0f, whiteSrgb.get(), nullptr, nullptr, doubleSidedFoliage);
  };

  Material groundMat = makeMat({0.82f, 0.82f, 0.82f, 1.0f}, false);
  Material foliageMat = makeMat({0.26f, 0.56f, 0.18f, 1.0f}, true);
  Material concreteMat = makeMat({0.26f, 0.56f, 0.18f, 1.0f}, false);

  auto cameraBufRes = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(cameraBufRes.isOk());

  SceneRenderView view{};
  auto [csmAtlas, csmTileSize] = pipeline.createDirectionalCascadeAtlas("surface-realism-csm");
  REQUIRE((csmAtlas != nullptr && csmTileSize > 0u));
  view.directionalCascadeAtlas = std::move(csmAtlas);
  view.directionalCascadeTileSize = csmTileSize;

  // --- 1. Metric Variable-Penumbra PCSS (contact-hardening near vs soft elevated occluder) ---
  {
    Mesh ground = createHorizontalQuad(*device, -16.0f, 16.0f, -16.0f, 16.0f, 0.0f);
    Mesh nearCaster = createHorizontalQuad(*device, -5.5f, -1.5f, -2.5f, 2.5f, 0.25f);
    Mesh farCaster = createHorizontalQuad(*device, 1.5f, 5.5f, -2.5f, 2.5f, 11.5f);

    const CameraRig cam = makeLookAt({0.0f, 16.0f, 0.01f}, {0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, -1.0f});
    const auto proj = makePerspective(0.95f, 1.0f, 0.5f, 100.0f);
    const std::array<float, 3> sunDir = {0.0f, -0.985f, -0.172f};
    const auto lightView = makeLookAt({0.0f, 24.0f, 4.2f}, {0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, -1.0f}).view;
    constexpr float kHalfW = 12.0f;
    constexpr float kNearZ = 1.0f;
    constexpr float kFarZ = 41.0f;
    const auto lightProj = makeOrtho(kHalfW, kHalfW, kNearZ, kFarZ);
    const auto csmVp = mulMat4(lightProj, lightView);

    std::vector<DrawItem> drawItems = {{.mesh = &ground, .material = &groundMat, .objectToWorld = makeIdentity()}};
    const std::vector<DrawItem> shadowCasters = {
        {.mesh = &nearCaster, .material = &groundMat, .objectToWorld = makeIdentity()},
        {.mesh = &farCaster, .material = &groundMat, .objectToWorld = makeIdentity()},
    };
    REQUIRE(pipeline.prepareDirectionalCascadePipelines(view.maskShadowCasters, shadowCasters,
                                                        view.maskShadowPipelinesByDrawItem));
    const DirectionalShadowCascadeInput csm{
        .atlas = *view.directionalCascadeAtlas,
        .opaquePipeline = *pipeline.localShadowCaster(),
        .cascadeViewProjections = {csmVp, csmVp, csmVp, csmVp},
        .tileSize = view.directionalCascadeTileSize,
        .maskPipelinesByDrawItem = view.maskShadowPipelinesByDrawItem,
    };

    const auto renderPcss = [&](float softnessTan, float maxPenumbra) -> std::vector<std::uint8_t> {
      pipeline.ensureLiveAttachments(view, kExtent, false, RenderPath::Deferred, true);
      CascadeTailGpu tail{};
      const float texelWorld = (2.0f * kHalfW) / static_cast<float>(view.directionalCascadeTileSize);
      for (int c = 0; c < 4; ++c) {
        tail.viewProjection[c] = csmVp;
        tail.texelWorldSize[c] = texelWorld;
        tail.depthSpan[c] = kFarZ - kNearZ;
      }
      tail.params[0] = static_cast<float>(view.directionalCascadeTileSize);
      tail.params[1] = 1.0f / static_cast<float>(view.directionalCascadeTileSize * 2u);
      tail.params[2] = softnessTan;
      tail.params[3] = softnessTan > 0.0f ? maxPenumbra : 0.0f;

      writeCameraUniform(*cameraBufRes.value(), pipeline.shadowLightSpaceBuffer(), cam, proj, lightView, lightProj,
                         sunDir, {1.0f, 0.98f, 0.95f}, 3.0f, 1.0f, 4u, tail, SkyTailGpu{});
      const auto prepared = pipeline.prepareLiveView(
          view, LiveViewPrepareInput{.extent = kExtent,
                                     .targetFormat = Format::Rgba8Unorm,
                                     .renderPathRequest = RenderPath::Deferred,
                                     .camera = {cam.view, proj, cam.world, cam.position},
                                     .effects = ViewEffectsSettings{},
                                     .hasEnvironment = false,
                                     .hasDirectionalLight = true,
                                     .drawItems = drawItems,
                                     .sceneGeneration = 1u,
                                     .cameraIdentity = 1u,
                                     .enableDeferredPath = true,
                                     .allowPlanar = false});
      REQUIRE(prepared.deferredActive);
      auto target = offscreenRes.value()->acquireTarget();
      REQUIRE(target.isOk());
      auto cmd = device->createCommandList();
      REQUIRE(cmd.isOk());
      static_cast<void>(pipeline.recordLiveView(
          view, prepared, *cmd.value(), *target.value(),
          LiveViewRecordBindings{.cameraUniformBuffer = *cameraBufRes.value(),
                                 .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
                                 .drawItems = drawItems,
                                 .shadowCasterDrawItems = shadowCasters,
                                 .finalColorState = ResourceState::TransferSource,
                                 .directionalCascades = &csm}));
      REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
      pipeline.commitLiveView(view, prepared, true);
      return readbackTarget(*device, *target.value(), kExtent);
    };

    const auto tentPxA = renderPcss(0.0f, 6.0f);
    const auto pcssPx = renderPcss(0.09f, 10.0f);
    const auto tentPxB = renderPcss(0.0f, 6.0f);

    // Count intermediate penumbra pixels (between 15% and 85% of lit intensity) on left (near) vs right (far) half.
    const auto sunlitRef = averageRgb(tentPxA, kExtent, 58, 8, 70, 20);
    const float loCut = sunlitRef[1] * 0.15f;
    const float hiCut = sunlitRef[1] * 0.85f;
    const auto countPenumbra = [&](const std::vector<std::uint8_t>& px, std::uint32_t x0, std::uint32_t x1) {
      std::uint32_t n = 0u;
      for (std::uint32_t y = 8; y < 120; ++y) {
        for (std::uint32_t x = x0; x < x1; ++x) {
          const float g = static_cast<float>(px[(static_cast<std::size_t>(y) * kExtent.width + x) * 4U + 1]);
          if (g > loCut && g < hiCut) ++n;
        }
      }
      return n;
    };
    const std::uint32_t tentFarPen = countPenumbra(tentPxA, 64, 124);
    const std::uint32_t pcssNearPen = countPenumbra(pcssPx, 4, 64);
    const std::uint32_t pcssFarPen = countPenumbra(pcssPx, 64, 124);

    // Elevated occluder casts a significantly wider penumbra than near-contact occluder and legacy Tent PCF.
    CHECK(pcssFarPen > pcssNearPen + 40u);
    CHECK(pcssFarPen > tentFarPen + 40u);
    // Clearing PCSS restores exact bit-identical 5x5 Tent PCF pixels.
    CHECK(tentPxA == tentPxB);
  }

  // --- 2. Two-Sided Backlit Foliage SSS vs Non-Foliage Invariance ---
  {
    Mesh leftFoliage = createVerticalQuadPlusZ(*device, -2.6f, -0.4f, -1.2f, 1.2f, 0.0f);
    Mesh rightConcrete = createVerticalQuadPlusZ(*device, 0.4f, 2.6f, -1.2f, 1.2f, 0.0f);
    std::vector<DrawItem> items = {
        {.mesh = &leftFoliage, .material = &foliageMat, .objectToWorld = makeIdentity()},
        {.mesh = &rightConcrete, .material = &concreteMat, .objectToWorld = makeIdentity()},
    };
    const CameraRig cam = makeLookAt({0.0f, 0.0f, 4.5f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f});
    const auto proj = makePerspective(0.95f, 1.0f, 0.2f, 60.0f);
    // Sun behind the quads shining toward +Z (toSun = {0, +0.15, -0.988} -> ndotl == 0 on front faces).
    const std::array<float, 3> sunDir = {0.0f, -0.15f, 0.988686f};
    const auto lightView = makeLookAt({0.0f, 3.0f, -18.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}).view;
    const auto lightProj = makeOrtho(8.0f, 8.0f, 0.5f, 40.0f);

    const auto renderSss = [&](float translucency) -> std::vector<std::uint8_t> {
      pipeline.ensureLiveAttachments(view, kExtent, false, RenderPath::Deferred, true);
      SkyTailGpu sky{};
      sky.cloudParams1[3] = translucency;
      writeCameraUniform(*cameraBufRes.value(), pipeline.shadowLightSpaceBuffer(), cam, proj, lightView, lightProj,
                         sunDir, {1.0f, 0.94f, 0.80f}, 3.5f, 0.0f, 0u, CascadeTailGpu{}, sky);
      const auto prepared = pipeline.prepareLiveView(
          view, LiveViewPrepareInput{.extent = kExtent,
                                     .targetFormat = Format::Rgba8Unorm,
                                     .renderPathRequest = RenderPath::Deferred,
                                     .camera = {cam.view, proj, cam.world, cam.position},
                                     .effects = ViewEffectsSettings{},
                                     .hasEnvironment = false,
                                     .hasDirectionalLight = true,
                                     .drawItems = items,
                                     .sceneGeneration = 2u,
                                     .cameraIdentity = 2u,
                                     .enableDeferredPath = true,
                                     .allowPlanar = false});
      REQUIRE(prepared.deferredActive);
      auto target = offscreenRes.value()->acquireTarget();
      REQUIRE(target.isOk());
      auto cmd = device->createCommandList();
      REQUIRE(cmd.isOk());
      static_cast<void>(pipeline.recordLiveView(
          view, prepared, *cmd.value(), *target.value(),
          LiveViewRecordBindings{.cameraUniformBuffer = *cameraBufRes.value(),
                                 .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
                                 .drawItems = items,
                                 .shadowCasterDrawItems = {},
                                 .finalColorState = ResourceState::TransferSource}));
      REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
      pipeline.commitLiveView(view, prepared, true);
      return readbackTarget(*device, *target.value(), kExtent);
    };

    const auto offPxA = renderSss(0.0f);
    const auto sssPx = renderSss(1.25f);
    const auto offPxB = renderSss(0.0f);

    const auto folOff = averageRgb(offPxA, kExtent, 20, 46, 50, 82);
    const auto folOn = averageRgb(sssPx, kExtent, 20, 46, 50, 82);
    const auto conOff = averageRgb(offPxA, kExtent, 78, 46, 108, 82);
    const auto conOn = averageRgb(sssPx, kExtent, 78, 46, 108, 82);

    // Backlit foliage receives luminous chlorophyll-warmed green transmission; non-foliage stays untouched.
    CHECK(folOn[1] > folOff[1] + 55.0f);
    CHECK(folOn[1] > folOn[2] + 35.0f);
    CHECK(std::abs(conOn[0] - conOff[0]) == 0.0f);
    CHECK(std::abs(conOn[1] - conOff[1]) == 0.0f);
    CHECK(std::abs(conOn[2] - conOff[2]) == 0.0f);
    CHECK(offPxA == offPxB);
  }

  // --- 3. Analytical Animated Water Rain Ripples (planarAndCausticsParams.w) ---
  {
    const auto waterVs = readSpirv(*manifest.resolveVertexSpirv("water_surface"));
    const auto waterFs = readSpirv(*manifest.resolveFragmentSpirv("water_surface"));
    const auto copyVs = readSpirv(*manifest.resolveVertexSpirv("temporal_antialiasing/composite"));
    const auto copyFs = readSpirv(*manifest.resolveFragmentSpirv("temporal_antialiasing/composite"));
    const std::array<SpecializationConstant, 1> exactLoadSpec{
        SpecializationConstant{.constantId = 0u, .value = 1u}};

    auto waterPipeRes = device->createPipeline({
        .vertexShader = {waterVs.data(), waterVs.size()},
        .fragmentShader = {waterFs.data(), waterFs.size()},
        .vertexInputLayout = atlantis::renderer::waterSurfaceVertexInputLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = sizeof(WaterSurfacePushConstants),
        .sampledTextureBindingCount = 6u,
        .hasCameraUniformBinding = true,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .colorBlendMode = ColorBlendMode::AlphaBlend,
        .cullMode = CullMode::None,
        .hasVertexStorageBuffer = true,
        .fragmentStorageBufferCount = 1u,
    });
    auto copyPipeRes = device->createPipeline({
        .vertexShader = {copyVs.data(), copyVs.size()},
        .fragmentShader = {copyFs.data(), copyFs.size()},
        .vertexInputLayout = fullscreenLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = 0u,
        .sampledTextureBindingCount = 1u,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = false,
        .depthWriteEnabled = false,
        .depthTestEnabled = false,
        .fragmentSpecializationConstants = exactLoadSpec,
    });
    auto waterHdrRes = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
    const auto gridVerts = atlantis::renderer::waterSurfaceGridVertices();
    const auto gridIdx = atlantis::renderer::waterSurfaceGridIndices();
    auto gridVb = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = gridVerts.size() * sizeof(float)});
    auto gridIb = device->createBuffer(
        {.purpose = BufferPurpose::Index, .sizeBytes = gridIdx.size() * sizeof(std::uint16_t), .indexType = IndexType::Uint16});
    auto waterSsbo = device->createBuffer({.purpose = BufferPurpose::Storage, .sizeBytes = sizeof(WaterSurfaceGpuRecord)});
    REQUIRE((waterPipeRes.isOk() && copyPipeRes.isOk() && waterHdrRes.isOk() && gridVb.isOk() && gridIb.isOk() &&
             waterSsbo.isOk()));
    std::memcpy(gridVb.value()->mappedData(), gridVerts.data(), gridVerts.size() * sizeof(float));
    std::memcpy(gridIb.value()->mappedData(), gridIdx.data(), gridIdx.size() * sizeof(std::uint16_t));

    Mesh riverbed = createHorizontalQuad(*device, -20.0f, 20.0f, -20.0f, 20.0f, -2.5f);
    std::vector<DrawItem> items = {{.mesh = &riverbed, .material = &groundMat, .objectToWorld = makeIdentity()}};
    const CameraRig cam = makeLookAt({0.0f, 8.5f, 10.5f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f});
    const auto proj = makePerspective(0.95f, 1.0f, 0.2f, 100.0f);
    const std::array<float, 3> sunDir = {0.0f, -0.62f, 0.7846f};  // specular glint toward camera
    const auto lightView = makeLookAt({0.0f, 12.0f, -14.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}).view;
    const auto lightProj = makeOrtho(16.0f, 16.0f, 0.5f, 50.0f);
    const auto invRelProj = atlantis::renderer::inverseRelativeProjection(cam.view, proj);

    const auto renderWater = [&](float rainIntensity, float timeSec) -> std::vector<std::uint8_t> {
      pipeline.ensureLiveAttachments(view, kExtent, true, RenderPath::Deferred, true);
      writeCameraUniform(*cameraBufRes.value(), pipeline.shadowLightSpaceBuffer(), cam, proj, lightView, lightProj,
                         sunDir, {1.0f, 0.96f, 0.90f}, 3.2f, 0.0f, 0u, CascadeTailGpu{}, SkyTailGpu{});

      WaterSurfaceGpuRecord rec{};
      rec.surfaceToWorld = {24.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f,
                            0.0f,  0.0f, 24.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f};
      rec.shallowColorAndDepth = {0.08f, 0.24f, 0.30f, 1.5f};
      rec.deepColorAndOpacity = {0.03f, 0.09f, 0.14f, 0.96f};
      rec.foamColorAndIntensity = {0.90f, 0.94f, 0.98f, 0.65f};
      rec.absorptionAndFoam = {0.75f, 0.5f, 0.3f, 1.0f};
      rec.waveParams = {0.3f, 0.0f, 1.0f, 0.0f};  // flat calm base waves so rain ripples isolate cleanly
      rec.flowAndOptics = {0.0f, -1.0f, 0.0f, 0.04f};
      rec.lightingAndTime = {0.10f, 2.2f, timeSec, 0.12f};
      rec.reflectionParams = {0.0f, 40.0f, 1.0f, 0.3f};
      rec.normalMapParams = {0.18f, 0.0f, 1.7f, 0.4f};
      rec.flowMapParams = {0.0f, 0.25f, 0.0f, 0.0f};
      rec.planarAndCausticsParams = {0.0f, 0.0f, 0.4f, rainIntensity};
      std::memcpy(waterSsbo.value()->mappedData(), &rec, sizeof(rec));

      const WaterSurfacesInput waterIn{
          .hdrTarget = *waterHdrRes.value(),
          .copyPipeline = *copyPipeRes.value(),
          .waterPipeline = *waterPipeRes.value(),
          .linearSampler = *linearClamp.value(),
          .depthSampler = *nearestClamp.value(),
          .gridVertexBuffer = *gridVb.value(),
          .gridIndexBuffer = *gridIb.value(),
          .instanceStorageBuffer = *waterSsbo.value(),
          .fallbackEnvironmentCube = fallbackCube.get(),
          .fallbackEnvironmentSampler = linearClamp.value().get(),
          .pushConstants = WaterSurfacePushConstants{
              .inverseRelativeProjection = invRelProj,
              .inverseExtent = {1.0f / static_cast<float>(kExtent.width), 1.0f / static_cast<float>(kExtent.height)},
              .firstInstance = 0u,
              .flags = 0u,
          },
          .instanceCount = 1u,
          .repeatLinearSampler = repeatLinear.value().get(),
          .defaultNormalMap = flatNormal.get(),
          .defaultFlowMap = neutralFlow.get(),
          .fallbackPlanarTexture = neutralFlow.get(),
      };

      const auto prepared = pipeline.prepareLiveView(
          view, LiveViewPrepareInput{.extent = kExtent,
                                     .targetFormat = Format::Rgba8Unorm,
                                     .renderPathRequest = RenderPath::Deferred,
                                     .camera = {cam.view, proj, cam.world, cam.position},
                                     .effects = ViewEffectsSettings{},
                                     .hasEnvironment = false,
                                     .hasDirectionalLight = true,
                                     .drawItems = items,
                                     .sceneGeneration = 3u,
                                     .cameraIdentity = 3u,
                                     .enableDeferredPath = true,
                                     .allowPlanar = false,
                                     .preserveSampleableDepth = true});
      REQUIRE(prepared.deferredActive);
      auto target = offscreenRes.value()->acquireTarget();
      REQUIRE(target.isOk());
      auto cmd = device->createCommandList();
      REQUIRE(cmd.isOk());
      static_cast<void>(pipeline.recordLiveView(
          view, prepared, *cmd.value(), *target.value(),
          LiveViewRecordBindings{.cameraUniformBuffer = *cameraBufRes.value(),
                                 .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
                                 .drawItems = items,
                                 .shadowCasterDrawItems = {},
                                 .finalColorState = ResourceState::TransferSource,
                                 .waterSurfaces = &waterIn}));
      REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
      pipeline.commitLiveView(view, prepared, true);
      return readbackTarget(*device, *target.value(), kExtent);
    };

    const auto calmA = renderWater(0.0f, 1.0f);
    const auto rainT1 = renderWater(1.4f, 1.0f);
    const auto rainT2 = renderWater(1.4f, 2.3f);
    const auto calmB = renderWater(0.0f, 1.0f);

    double diffRainVsCalm = 0.0;
    double diffTimeAnim = 0.0;
    std::uint32_t count = 0u;
    for (std::uint32_t y = 24; y < 112; ++y) {
      for (std::uint32_t x = 16; x < 112; ++x) {
        const std::size_t off = (static_cast<std::size_t>(y) * kExtent.width + x) * 4U;
        diffRainVsCalm += std::abs(static_cast<int>(rainT1[off + 1]) - static_cast<int>(calmA[off + 1]));
        diffTimeAnim += std::abs(static_cast<int>(rainT2[off + 1]) - static_cast<int>(rainT1[off + 1]));
        ++count;
      }
    }
    CHECK(diffRainVsCalm / static_cast<double>(count) >= 4.0);
    CHECK(diffTimeAnim / static_cast<double>(count) >= 3.0);
    CHECK(calmA == calmB);
  }

  pipeline.retireView(view);
  pipeline.shutdown();
}
