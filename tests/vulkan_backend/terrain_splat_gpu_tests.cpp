// Spec 0313 / ADR 0347: headless real-GPU verification of MaterialKind::PbrTerrainSplat
// under Fatal Vulkan Validation Layers (Deferred G-Buffer writer + Forward IBL & DirectLit,
// 4-layer splat decoding, boundary-safe height-blend dominance, macro RGB*2 tinting & AO).

#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/environment_lighting.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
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
#include <string>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using atlantis::renderer::DrawItem;
using atlantis::renderer::EnvironmentLighting;
using atlantis::renderer::LiveViewPrepareInput;
using atlantis::renderer::LiveViewRecordBindings;
using atlantis::renderer::Material;
using atlantis::renderer::MaterialAlphaMode;
using atlantis::renderer::MaterialEnvironmentBinding;
using atlantis::renderer::MaterialPushConstantLayout;
using atlantis::renderer::Mesh;
using atlantis::renderer::PreparedLiveView;
using atlantis::renderer::RenderPath;
using atlantis::renderer::RenderPipelineShaderSet;
using atlantis::renderer::SceneRenderPipeline;
using atlantis::renderer::SceneRenderView;
using atlantis::renderer::ShaderPairBlob;
using atlantis::renderer::TerrainSplatBinding;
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
using atlantis::rhi::ResourceState;
using atlantis::rhi::SampledTexture;
using atlantis::rhi::SampledTextureDimension;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::SampledTextureUploadRegion;
using atlantis::rhi::Sampler;
using atlantis::rhi::VertexAttributeFormat;
using atlantis::rhi::VertexInputLayout;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformBytes = 14704;

struct TerrainVertex {
  float pos[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(sizeof(TerrainVertex) == 48);

[[nodiscard]] VertexInputLayout terrainVertexLayout() {
  return {sizeof(TerrainVertex),
          {{0, offsetof(TerrainVertex, pos), VertexAttributeFormat::Float3},
           {1, offsetof(TerrainVertex, uv), VertexAttributeFormat::Float2},
           {2, offsetof(TerrainVertex, normal), VertexAttributeFormat::Float3},
           {3, offsetof(TerrainVertex, tangent), VertexAttributeFormat::Float4}}};
}

[[nodiscard]] VertexInputLayout shadowPosLayout() {
  return {sizeof(TerrainVertex), {{0, offsetof(TerrainVertex, pos), VertexAttributeFormat::Float3}}};
}

[[nodiscard]] VertexInputLayout unlitUvLayout() {
  return {sizeof(TerrainVertex),
          {{0, offsetof(TerrainVertex, pos), VertexAttributeFormat::Float3},
           {1, offsetof(TerrainVertex, uv), VertexAttributeFormat::Float2}}};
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
      0.0f, 0.0f, -1.0f / (farZ - nearZ), 0.0f,
      0.0f, 0.0f, nearZ / (nearZ - farZ), 1.0f,
  };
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
  const std::array<float, 16> view{
      s[0], u[0], -f[0], 0.0f,
      s[1], u[1], -f[1], 0.0f,
      s[2], u[2], -f[2], 0.0f,
      -dot(s, eye), -dot(u, eye), dot(f, eye), 1.0f,
  };
  const std::array<float, 16> world{
      s[0], s[1], s[2], 0.0f,
      u[0], u[1], u[2], 0.0f,
      -f[0], -f[1], -f[2], 0.0f,
      eye[0], eye[1], eye[2], 1.0f,
  };
  return {.view = view, .world = world, .position = eye};
}

[[nodiscard]] Mesh createTerrainQuad(Device& device, float halfSize) {
  const std::array<TerrainVertex, 4> verts{{
      {{-halfSize, 0.0f, halfSize}, {0.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{halfSize, 0.0f, halfSize}, {1.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{halfSize, 0.0f, -halfSize}, {1.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-halfSize, 0.0f, -halfSize}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
  REQUIRE(vb.isOk());
  std::memcpy(vb.value()->mappedData(), verts.data(), sizeof(verts));
  auto ib = device.createBuffer(
      {.purpose = BufferPurpose::Index, .sizeBytes = sizeof(indices), .indexType = IndexType::Uint16});
  REQUIRE(ib.isOk());
  std::memcpy(ib.value()->mappedData(), indices.data(), sizeof(indices));
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6U, {0.0f, 0.0f, 0.0f},
              atlantis::renderer::MeshLocalBounds{{-halfSize, -0.1f, -halfSize}, {halfSize, 0.1f, halfSize}});
}

[[nodiscard]] std::unique_ptr<SampledTexture> uploadTexture(Device& device, SampledTextureFormat fmt, Extent2D ext,
                                                            std::span<const std::uint8_t> rgba) {
  auto tex = device.createSampledTexture({.extent = ext, .format = fmt, .mipLevelCount = 1});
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

[[nodiscard]] std::unique_ptr<SampledTexture> uploadSolidCubemap(Device& device, std::array<std::uint8_t, 4> rgba) {
  auto tex = device.createSampledTexture({
      .extent = {1u, 1u},
      .format = SampledTextureFormat::Rgba8Unorm,
      .dimension = SampledTextureDimension::TextureCube,
      .mipLevelCount = 1u,
  });
  REQUIRE(tex.isOk());
  std::array<std::uint8_t, 24> pixels{};
  std::array<SampledTextureUploadRegion, 6> regions{};
  for (std::uint32_t face = 0u; face < 6u; ++face) {
    std::memcpy(pixels.data() + static_cast<std::size_t>(face) * 4u, rgba.data(), 4u);
    regions[face] = SampledTextureUploadRegion{
        .bufferOffsetBytes = static_cast<std::size_t>(face) * 4u,
        .mipLevel = 0u,
        .arrayLayer = face,
        .extent = {1u, 1u},
    };
  }
  auto staging = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = pixels.size()});
  REQUIRE(staging.isOk());
  std::memcpy(staging.value()->mappedData(), pixels.data(), pixels.size());
  auto target = device.createOffscreenTarget({.extent = {4, 4}, .format = Format::Rgba8Unorm});
  REQUIRE(target.isOk());
  auto acquired = target.value()->acquireTarget();
  REQUIRE(acquired.isOk());
  auto cmd = device.createCommandList();
  REQUIRE(cmd.isOk());
  atlantis::render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("cube");
  const auto pass = builder.declarePass("upload-cube");
  builder.writes(pass, res, ResourceState::TransferDestination);
  builder.setExecute(pass, [&](atlantis::rhi::CommandList& c) {
    c.copyBufferToTexture(*staging.value(), *tex.value(), regions);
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

void writeCameraAndLightUniform(Buffer& cameraBuf, Buffer& shadowLightBuf, const CameraRig& cam,
                                const std::array<float, 16>& proj, const std::array<float, 16>& lightView,
                                const std::array<float, 16>& lightProj) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  std::memcpy(dst + 0, cam.view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  const std::uint32_t dirCount = 1;
  std::memcpy(dst + 128, &dirCount, 4);
  const std::array<float, 8> dirLight{0.0f, -1.0f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f, 2.8f};
  std::memcpy(dst + 144, dirLight.data(), sizeof(dirLight));
  std::memcpy(dst + 2224, cam.position.data(), sizeof(cam.position));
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

[[nodiscard]] std::array<std::uint8_t, 4> samplePixel(const std::vector<std::uint8_t>& rgba, Extent2D ext,
                                                      std::uint32_t x, std::uint32_t y) {
  const std::size_t off = (static_cast<std::size_t>(y) * ext.width + x) * 4U;
  return {rgba[off], rgba[off + 1], rgba[off + 2], rgba[off + 3]};
}

[[nodiscard]] std::pair<std::uint32_t, std::uint32_t> projectToPixel(const CameraRig& cam,
                                                                     const std::array<float, 16>& proj,
                                                                     Extent2D ext, std::array<float, 3> world) {
  const auto mulVec = [](const std::array<float, 16>& m, std::array<float, 4> v) -> std::array<float, 4> {
    std::array<float, 4> out{};
    for (int r = 0; r < 4; ++r) {
      out[r] = m[0 * 4 + r] * v[0] + m[1 * 4 + r] * v[1] + m[2 * 4 + r] * v[2] + m[3 * 4 + r] * v[3];
    }
    return out;
  };
  const auto v = mulVec(cam.view, {world[0], world[1], world[2], 1.0f});
  const auto c = mulVec(proj, v);
  REQUIRE(c[3] > 0.0f);
  const float fx = ((c[0] / c[3]) * 0.5f + 0.5f) * static_cast<float>(ext.width);
  const float fy = ((c[1] / c[3]) * 0.5f + 0.5f) * static_cast<float>(ext.height);
  const auto px = static_cast<std::uint32_t>(std::clamp(static_cast<int>(std::floor(fx)), 0, static_cast<int>(ext.width) - 1));
  const auto py = static_cast<std::uint32_t>(std::clamp(static_cast<int>(std::floor(fy)), 0, static_cast<int>(ext.height) - 1));
  return {px, py};
}

}  // namespace

TEST_CASE("Spec 0313: PbrTerrainSplat renders 4-layer splat, height-blend dominance, and macro tinting on Deferred and Forward IBL",
          "[vulkan_backend][gpu][terrain_splat][spec0313]") {
  constexpr Extent2D kExtent{256, 256};

  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Terrain Splat GPU Test", .enableValidationLayers = true});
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
  shaders.pbrDirectLitNormalMap = loadPair("pbr_direct_lit_normal_map", terrainVertexLayout());
  shaders.pbrTerrainSplatIbl = loadPair("pbr_terrain_splat_ibl", terrainVertexLayout());
  shaders.pbrTerrainSplatDirectLit = loadPair("pbr_terrain_splat_direct_lit", terrainVertexLayout());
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

  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExtent, false, std::nullopt, false);
  auto offscreen = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());
  auto cameraBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(cameraBuf.isOk());
  auto clampSampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(clampSampler.isOk());

  // 2x2 packed 64x64 albedo+height atlas (SRGB):
  //   Q0 (TL, layer 0): bright RED   (230, 35, 30), low height (40)
  //   Q1 (TR, layer 1): bright GREEN (35, 225, 45), HIGH height (240)
  //   Q2 (BL, layer 2): bright BLUE  (35, 65, 235), mid height (140)
  //   Q3 (BR, layer 3): bright YELLOW (235, 220, 40), mid height (140)
  std::vector<std::uint8_t> albedoAtlas(64U * 64U * 4U);
  std::vector<std::uint8_t> normalAtlas(64U * 64U * 4U);
  std::vector<std::uint8_t> armAtlas(64U * 64U * 4U);
  for (std::uint32_t y = 0; y < 64; ++y) {
    for (std::uint32_t x = 0; x < 64; ++x) {
      const std::size_t off = (static_cast<std::size_t>(y) * 64U + x) * 4U;
      const bool right = (x >= 32);
      const bool bottom = (y >= 32);
      std::array<std::uint8_t, 4> col{};
      if (!bottom && !right) col = {230, 35, 30, 40};
      else if (!bottom && right) col = {35, 225, 45, 240};
      else if (bottom && !right) col = {35, 65, 235, 140};
      else col = {235, 220, 40, 140};
      std::memcpy(albedoAtlas.data() + off, col.data(), 4U);
      const std::array<std::uint8_t, 4> nrm{128, 128, 255, 255};
      std::memcpy(normalAtlas.data() + off, nrm.data(), 4U);
      const std::array<std::uint8_t, 4> arm{255, 225, 0, 255};
      std::memcpy(armAtlas.data() + off, arm.data(), 4U);
    }
  }
  auto albedoTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {64, 64}, albedoAtlas);
  auto normalTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {64, 64}, normalAtlas);
  auto armTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {64, 64}, armAtlas);

  // 32x32 splat weight map (UNORM):
  //   TL (u<0.4, v<0.5): pure layer 0 (R=255)
  //   Center band (0.4<=u<=0.6, v<0.5): 50/50 layer 0 & layer 1 (R=128, G=128) -> height blend must pick GREEN!
  //   TR (u>0.6, v<0.5): pure layer 1 (G=255)
  //   BL (u<0.5, v>=0.5): pure layer 2 (B=255)
  //   BR (u>=0.5, v>=0.5): pure layer 3 (A=255)
  std::vector<std::uint8_t> splatWeights(32U * 32U * 4U, 0);
  for (std::uint32_t y = 0; y < 32; ++y) {
    for (std::uint32_t x = 0; x < 32; ++x) {
      const std::size_t off = (static_cast<std::size_t>(y) * 32U + x) * 4U;
      if (y < 16) {
        if (x < 12) splatWeights[off + 0] = 255;
        else if (x < 20) {
          splatWeights[off + 0] = 128;
          splatWeights[off + 1] = 128;
        } else splatWeights[off + 1] = 255;
      } else {
        if (x < 16) splatWeights[off + 2] = 255;
        else splatWeights[off + 3] = 255;
      }
    }
  }
  auto splatTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {32, 32}, splatWeights);

  // Neutral macro tint (188,188,188,255 in sRGB ~= 0.50 linear -> * 2.0 == 1.0 neutral) vs dark tint (64,64,64,255).
  const std::array<std::uint8_t, 4> neutralMacroPx{188, 188, 188, 255};
  const std::array<std::uint8_t, 4> darkMacroPx{64, 64, 64, 255};
  auto neutralMacroTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, neutralMacroPx);
  auto darkMacroTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, darkMacroPx);

  auto envCube = uploadSolidCubemap(*device, {70, 80, 95, 255});
  const std::array<std::uint8_t, 4> dfgPx{220, 40, 0, 255};
  auto dfgTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, dfgPx);
  const EnvironmentLighting env{
      .prefilteredEnvironment = *envCube,
      .environmentSampler = *clampSampler.value(),
      .dfgLut = *dfgTex,
      .dfgSampler = *clampSampler.value(),
  };

  const auto terrainVert = readSpirv(*manifest.resolveVertexSpirv("pbr_terrain_splat_ibl"));
  const auto terrainFragIbl = readSpirv(*manifest.resolveFragmentSpirv("pbr_terrain_splat_ibl"));

  const auto makeTerrainMat = [&](const SampledTexture* macroTex) {
    auto p = device->createPipeline({
        .vertexShader = {terrainVert.data(), terrainVert.size()},
        .fragmentShader = {terrainFragIbl.data(), terrainFragIbl.size()},
        .vertexInputLayout = terrainVertexLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 8,
    });
    REQUIRE(p.isOk());
    TerrainSplatBinding splat{};
    splat.macroTintMap = macroTex;
    splat.layerAlbedoHeightAtlas = albedoTex.get();
    splat.layerNormalAtlas = normalTex.get();
    splat.layerArmAtlas = armTex.get();
    splat.layerTiling = {1.0f, 1.0f, 1.0f, 1.0f};
    splat.heightContrast = 0.08f;
    splat.macroStrength = 1.0f;
    splat.normalStrength = 1.0f;
    splat.meshUvTiling = false;
    auto mat = std::make_unique<Material>(
        std::move(p.value()), MaterialPushConstantLayout::PbrTerrainSplat, splatTex.get(), clampSampler.value().get(),
        std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 1.0f, MaterialEnvironmentBinding::Ibl, nullptr, 0.0f, 0.0f,
        std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f,
        nullptr, nullptr, nullptr, false, splat);
    return mat;
  };

  auto neutralMat = makeTerrainMat(neutralMacroTex.get());
  auto darkMat = makeTerrainMat(darkMacroTex.get());
  Mesh terrainMesh = createTerrainQuad(*device, 4.0f);

  // Top-down camera looking straight at terrain quad [-4, +4] x [-4, +4].
  const CameraRig cam = makeLookAt({0.0f, 8.0f, 0.01f}, {0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, -1.0f});
  const auto proj = makePerspective(1.05f, 1.0f, 0.2f, 40.0f);
  const auto lightView = makeLookAt({0.0f, 12.0f, 0.1f}, {0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, -1.0f}).view;
  const auto lightProj = makeOrtho(8.0f, 8.0f, 1.0f, 30.0f);
  writeCameraAndLightUniform(*cameraBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, proj, lightView, lightProj);

  const auto renderTerrain = [&](RenderPath path, Material* mat) {
    std::vector<DrawItem> items{{.mesh = &terrainMesh, .material = mat, .objectToWorld = makeIdentity()}};
    const PreparedLiveView prepared = pipeline.prepareLiveView(
        view,
        LiveViewPrepareInput{
            .extent = kExtent,
            .targetFormat = Format::Rgba8Unorm,
            .renderPathRequest = path,
            .camera = {.view = cam.view, .projection = proj, .worldMatrix = cam.world, .worldPosition = cam.position},
            .hasEnvironment = true,
            .hasDirectionalLight = true,
            .drawItems = items,
            .materialsAddedThisFrame = true,
            .sceneGeneration = 1,
            .enableDeferredPath = true,
        });
    if (path == RenderPath::Deferred) {
      REQUIRE(prepared.deferredActive);
    }
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    (void)pipeline.recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *cameraBuf.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = items,
            .shadowCasterDrawItems = items,
            .environmentLighting = &env,
            .finalColorState = ResourceState::TransferSource,
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    return readbackTarget(*device, *target.value(), kExtent);
  };

  const auto [p0x, p0y] = projectToPixel(cam, proj, kExtent, {-2.8f, 0.0f, -2.0f});  // Layer 0 (RED)
  const auto [pbx, pby] = projectToPixel(cam, proj, kExtent, {0.0f, 0.0f, -2.0f});   // 50/50 R+G height-blend (GREEN wins!)
  const auto [p1x, p1y] = projectToPixel(cam, proj, kExtent, {2.8f, 0.0f, -2.0f});   // Layer 1 (GREEN)
  const auto [p2x, p2y] = projectToPixel(cam, proj, kExtent, {-2.0f, 0.0f, 2.0f});   // Layer 2 (BLUE)
  const auto [p3x, p3y] = projectToPixel(cam, proj, kExtent, {2.0f, 0.0f, 2.0f});    // Layer 3 (YELLOW)

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto rgba = renderTerrain(path, neutralMat.get());
    const auto q0 = samplePixel(rgba, kExtent, p0x, p0y);
    const auto qb = samplePixel(rgba, kExtent, pbx, pby);
    const auto q1 = samplePixel(rgba, kExtent, p1x, p1y);
    const auto q2 = samplePixel(rgba, kExtent, p2x, p2y);
    const auto q3 = samplePixel(rgba, kExtent, p3x, p3y);

    // Four distinct splat layers decode to the expected RGB primaries.
    CHECK(static_cast<int>(q0[0]) > static_cast<int>(q0[1]) + 60);
    CHECK(static_cast<int>(q0[0]) > static_cast<int>(q0[2]) + 60);
    CHECK(static_cast<int>(q1[1]) > static_cast<int>(q1[0]) + 60);
    CHECK(static_cast<int>(q1[1]) > static_cast<int>(q1[2]) + 60);
    CHECK(static_cast<int>(q2[2]) > static_cast<int>(q2[0]) + 60);
    CHECK(static_cast<int>(q2[2]) > static_cast<int>(q2[1]) + 40);
    CHECK(static_cast<int>(q3[0]) > static_cast<int>(q3[2]) + 60);
    CHECK(static_cast<int>(q3[1]) > static_cast<int>(q3[2]) + 60);

    // Height-blend dominance: on 50/50 R/G seam, high-height layer 1 (GREEN) dominates low-height layer 0 (RED).
    CHECK(static_cast<int>(qb[1]) > static_cast<int>(qb[0]) + 55);

    // Macro tint modulation: dark macroTintMap darkens rendered terrain significantly.
    const auto darkRgba = renderTerrain(path, darkMat.get());
    const auto darkQ0 = samplePixel(darkRgba, kExtent, p0x, p0y);
    CHECK(static_cast<int>(darkQ0[0]) + 40 < static_cast<int>(q0[0]));
  }

  view.retire();
  pipeline.shutdown();
  REQUIRE(device->waitIdle().isOk());
}

TEST_CASE("Spec 0336: Texture2DArray 8-layer PbrTerrainSplatArray (height blend, anti-tiling, slope triplanar) and Deferred TerrainBaseBlend pass Fatal VVL",
          "[vulkan_backend][gpu][terrain_splat][spec0336]") {
  constexpr Extent2D kExtent{256, 256};

  auto manifestResult = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestResult.isOk());
  const ShaderManifest& manifest = manifestResult.value();

  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Terrain Array & Base Blend GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<Device> device = std::move(deviceResult.value());

  RenderPipelineShaderSet shaders{};
  for (const auto& entry : manifest.entries) {
    shaders.artifacts[entry.id] = {manifest.rootDirectory / entry.vertexSpirv,
                                   manifest.rootDirectory / entry.fragmentSpirv};
  }
  const auto loadPair = [&](const char* id, const VertexInputLayout& layout) -> ShaderPairBlob {
    return {layout, readSpirv(*manifest.resolveVertexSpirv(id)), readSpirv(*manifest.resolveFragmentSpirv(id))};
  };
  const VertexInputLayout pbrBasicLayout{sizeof(TerrainVertex),
                                         {{0, offsetof(TerrainVertex, pos), VertexAttributeFormat::Float3},
                                          {1, offsetof(TerrainVertex, uv), VertexAttributeFormat::Float2},
                                          {2, offsetof(TerrainVertex, normal), VertexAttributeFormat::Float3}}};
  shaders.pbrIbl = loadPair("pbr_ibl", pbrBasicLayout);
  shaders.pbrDirectLit = loadPair("pbr_direct_lit", pbrBasicLayout);
  shaders.pbrDirectLitNormalMap = loadPair("pbr_direct_lit_normal_map", terrainVertexLayout());
  shaders.pbrTerrainSplatIbl = loadPair("pbr_terrain_splat_ibl", terrainVertexLayout());
  shaders.pbrTerrainSplatDirectLit = loadPair("pbr_terrain_splat_direct_lit", terrainVertexLayout());
  shaders.pbrTerrainSplatArrayIbl = loadPair("pbr_terrain_splat_array_ibl", terrainVertexLayout());
  shaders.pbrTerrainSplatArrayDirectLit = loadPair("pbr_terrain_splat_array_direct_lit", terrainVertexLayout());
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

  SceneRenderView view;
  pipeline.ensureLiveAttachments(view, kExtent, false, std::nullopt, false);
  auto offscreen = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());
  auto cameraBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(cameraBuf.isOk());

  // Upload 8-slice Texture2DArray for Albedo+Height, Normal, and ARM.
  const auto uploadArray8 = [&](SampledTextureFormat fmt, const std::array<std::array<std::uint8_t, 4>, 8>& colors) {
    constexpr std::uint32_t kDim = 8u;
    auto tex = device->createSampledTexture({
        .extent = {kDim, kDim},
        .format = fmt,
        .dimension = SampledTextureDimension::Texture2DArray,
        .mipLevelCount = 1u,
        .arrayLayerCount = 8u,
    });
    REQUIRE(tex.isOk());
    CHECK(tex.value()->arrayLayerCount() == 8u);
    const std::size_t sliceBytes = kDim * kDim * 4u;
    std::vector<std::uint8_t> pixels(sliceBytes * 8u);
    std::array<SampledTextureUploadRegion, 8> regions{};
    for (std::uint32_t l = 0; l < 8u; ++l) {
      for (std::uint32_t i = 0; i < kDim * kDim; ++i) {
        std::memcpy(pixels.data() + l * sliceBytes + i * 4u, colors[l].data(), 4u);
      }
      regions[l] = {.bufferOffsetBytes = l * sliceBytes, .mipLevel = 0u, .arrayLayer = l, .extent = {kDim, kDim}};
    }
    auto staging = device->createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = pixels.size()});
    REQUIRE(staging.isOk());
    std::memcpy(staging.value()->mappedData(), pixels.data(), pixels.size());
    auto tmpTarget = device->createOffscreenTarget({.extent = {4, 4}, .format = Format::Rgba8Unorm});
    REQUIRE(tmpTarget.isOk());
    auto acquired = tmpTarget.value()->acquireTarget();
    REQUIRE(acquired.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    atlantis::render_graph::RenderGraphBuilder builder;
    const auto res = builder.declareResource("arr");
    const auto pass = builder.declarePass("upload-arr");
    builder.writes(pass, res, ResourceState::TransferDestination);
    builder.setExecute(pass, [&](atlantis::rhi::CommandList& c) {
      c.copyBufferToTexture(*staging.value(), *tex.value(), regions);
    });
    const auto compiled = builder.compile();
    REQUIRE(compiled.isOk());
    atlantis::render_graph::execute(compiled.value(),
                                    {{.resource = compiled.value().resourceAt(0),
                                      .sampledTexture = tex.value().get(),
                                      .incomingState = ResourceState::Undefined,
                                      .finalState = ResourceState::ShaderRead}},
                                    *cmd.value());
    REQUIRE(device->submit(std::move(cmd.value()), *acquired.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    return std::move(tex.value());
  };

  // Distinct RGB colors across 8 slices; slice 5 (bright cyan) + slice 7 (warm orange) test weight1!
  const std::array<std::array<std::uint8_t, 4>, 8> kSliceAlbedos{{
      {210, 30, 30, 80},    // 0: Red (low height)
      {30, 210, 30, 220},   // 1: Green (high height)
      {30, 40, 220, 128},   // 2: Blue
      {220, 220, 30, 128},  // 3: Yellow
      {200, 40, 210, 128},  // 4: Magenta
      {30, 220, 220, 128},  // 5: Cyan
      {220, 220, 220, 128}, // 6: Light Gray
      {235, 130, 25, 200},  // 7: Orange (steep slope layer)
  }};
  const std::array<std::array<std::uint8_t, 4>, 8> kFlatNormals{{
      {128, 128, 255, 255}, {128, 128, 255, 255}, {128, 128, 255, 255}, {128, 128, 255, 255},
      {128, 128, 255, 255}, {128, 128, 255, 255}, {128, 128, 255, 255}, {128, 128, 255, 255},
  }};
  const std::array<std::array<std::uint8_t, 4>, 8> kArms{{
      {255, 215, 0, 255}, {255, 215, 0, 255}, {255, 215, 0, 255}, {255, 215, 0, 255},
      {255, 215, 0, 255}, {255, 215, 0, 255}, {255, 215, 0, 255}, {255, 215, 0, 255},
  }};

  auto albedoArr = uploadArray8(SampledTextureFormat::Rgba8Srgb, kSliceAlbedos);
  auto normalArr = uploadArray8(SampledTextureFormat::Rgba8Unorm, kFlatNormals);
  auto armArr = uploadArray8(SampledTextureFormat::Rgba8Unorm, kArms);

  // Left half: weight0 = layer 1 (Green); Right half: weight1 = layer 5 (Cyan) & layer 7 (Orange).
  constexpr std::uint32_t kWDim = 16u;
  std::vector<std::uint8_t> w0Px(kWDim * kWDim * 4u, 0u);
  std::vector<std::uint8_t> w1Px(kWDim * kWDim * 4u, 0u);
  for (std::uint32_t y = 0; y < kWDim; ++y) {
    for (std::uint32_t x = 0; x < kWDim; ++x) {
      const std::size_t off = (y * kWDim + x) * 4u;
      if (x < kWDim / 2u) {
        w0Px[off + 1] = 255u;  // Layer 1 (Green)
      } else if (y < kWDim / 2u) {
        w1Px[off + 1] = 255u;  // Layer 5 (Cyan)
      } else {
        w1Px[off + 3] = 255u;  // Layer 7 (Orange)
      }
    }
  }
  auto w0Tex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {kWDim, kWDim}, w0Px);
  auto w1Tex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {kWDim, kWDim}, w1Px);
  const std::array<std::uint8_t, 4> neutralMacro{188, 188, 188, 255};
  auto macroTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, neutralMacro);

  auto repeatSampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
  auto clampSampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(repeatSampler.isOk());
  REQUIRE(clampSampler.isOk());

  auto envCube = uploadSolidCubemap(*device, {110, 110, 110, 255});
  const std::array<std::uint8_t, 4> dfgPx{220, 40, 0, 255};
  auto dfgTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, dfgPx);
  const EnvironmentLighting env{
      .prefilteredEnvironment = *envCube,
      .environmentSampler = *clampSampler.value(),
      .dfgLut = *dfgTex,
      .dfgSampler = *clampSampler.value(),
  };

  const auto arrVert = readSpirv(*manifest.resolveVertexSpirv("pbr_terrain_splat_array_ibl"));
  const auto arrFragIbl = readSpirv(*manifest.resolveFragmentSpirv("pbr_terrain_splat_array_ibl"));
  auto arrPipe = device->createPipeline({
      .vertexShader = {arrVert.data(), arrVert.size()},
      .fragmentShader = {arrFragIbl.data(), arrFragIbl.size()},
      .vertexInputLayout = terrainVertexLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 128,
      .sampledTextureBindingCount = 9,
  });
  REQUIRE(arrPipe.isOk());

  atlantis::renderer::TerrainSplatArrayBinding arrBind{};
  arrBind.splatWeightMap1 = w1Tex.get();
  arrBind.macroTintMap = macroTex.get();
  arrBind.layerAlbedoHeightArray = albedoArr.get();
  arrBind.layerNormalArray = normalArr.get();
  arrBind.layerArmArray = armArr.get();
  arrBind.layerTiling = {0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f};
  arrBind.layerCount = 8u;
  arrBind.heightContrast = 0.15f;
  arrBind.macroStrength = 1.0f;
  arrBind.normalStrength = 1.0f;
  arrBind.antiTileStrength = 0.6f;
  arrBind.slopeTriplanarStrength = 0.85f;
  arrBind.slopeTriplanarThreshold = 0.72f;
  arrBind.slopeLayerIndex = 7u;

  auto terrainMat = std::make_unique<Material>(
      std::move(arrPipe.value()), MaterialPushConstantLayout::PbrTerrainSplatArray, w0Tex.get(),
      repeatSampler.value().get(), std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 1.0f,
      MaterialEnvironmentBinding::Ibl, nullptr, 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
      std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f, nullptr, nullptr, nullptr, false, std::nullopt,
      arrBind);
  Mesh terrainMesh = createTerrainQuad(*device, 4.0f);

  // Bright white non-terrain box sitting at y=[0.0, 0.4] on top of the green left side of the terrain.
  const std::array<std::uint8_t, 4> whitePx{240, 240, 240, 255};
  auto whiteTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, whitePx);
  const auto pbrVert = readSpirv(*manifest.resolveVertexSpirv("pbr_ibl"));
  const auto pbrFrag = readSpirv(*manifest.resolveFragmentSpirv("pbr_ibl"));
  auto boxPipe = device->createPipeline({
      .vertexShader = {pbrVert.data(), pbrVert.size()},
      .fragmentShader = {pbrFrag.data(), pbrFrag.size()},
      .vertexInputLayout = {sizeof(TerrainVertex),
                            {{0, offsetof(TerrainVertex, pos), VertexAttributeFormat::Float3},
                             {1, offsetof(TerrainVertex, uv), VertexAttributeFormat::Float2},
                             {2, offsetof(TerrainVertex, normal), VertexAttributeFormat::Float3}}},
      .colorFormat = HdrFormat::Rgba16Float,
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 128,
      .sampledTextureBindingCount = 5,
  });
  REQUIRE(boxPipe.isOk());
  auto whiteMat = std::make_unique<Material>(
      std::move(boxPipe.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(), clampSampler.value().get(),
      std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.9f, MaterialEnvironmentBinding::Ibl, nullptr, 0.0f, 0.0f,
      std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f,
      whiteTex.get());
  Mesh propQuad = createTerrainQuad(*device, 0.9f);
  std::array<float, 16> propXform = makeIdentity();
  propXform[12] = -2.0f;
  propXform[13] = 0.08f;  // 8 cm above terrainY=0 -> inside blendHeightMeters=0.8m!
  propXform[14] = 0.0f;

  // Build TerrainBaseBlend pipeline + height(y=0) + dark green terrain albedo map.
  const auto tbVert = readSpirv(*manifest.resolveVertexSpirv("deferred/terrain_base_blend"));
  const auto tbFrag = readSpirv(*manifest.resolveFragmentSpirv("deferred/terrain_base_blend"));
  auto tbPipe = device->createPipeline({
      .vertexShader = {tbVert.data(), tbVert.size()},
      .fragmentShader = {tbFrag.data(), tbFrag.size()},
      .vertexInputLayout = fullscreenLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(atlantis::renderer::TerrainBaseBlendPushConstants),
      .sampledTextureBindingCount = 5,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .colorBlendMode = atlantis::rhi::ColorBlendMode::AlphaBlend,
      .cullMode = atlantis::rhi::CullMode::None,
  });
  REQUIRE(tbPipe.isOk());
  // 4x4 height map: heightNorm = 0.5 -> terrainY = 0.0 for heightMinY=-2, heightMaxY=2; mask = 255.
  std::vector<std::uint8_t> tbH(4 * 4 * 4);
  std::vector<std::uint8_t> tbA(4 * 4 * 4);
  for (std::size_t i = 0; i < 16; ++i) {
    tbH[i * 4 + 0] = 128u;
    tbH[i * 4 + 1] = 0u;
    tbH[i * 4 + 2] = 0u;
    tbH[i * 4 + 3] = 255u;
    tbA[i * 4 + 0] = 20u;
    tbA[i * 4 + 1] = 180u;
    tbA[i * 4 + 2] = 20u;
    tbA[i * 4 + 3] = 255u;
  }
  auto tbHTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {4, 4}, tbH);
  auto tbATex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {4, 4}, tbA);

  const CameraRig cam = makeLookAt({0.0f, 8.0f, 0.01f}, {0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, -1.0f});
  const auto proj = makePerspective(1.05f, 1.0f, 0.2f, 40.0f);
  const auto lightView = makeLookAt({0.0f, 12.0f, 0.1f}, {0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, -1.0f}).view;
  const auto lightProj = makeOrtho(8.0f, 8.0f, 1.0f, 30.0f);
  writeCameraAndLightUniform(*cameraBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, proj, lightView, lightProj);

  std::vector<DrawItem> items{
      {.mesh = &terrainMesh, .material = terrainMat.get(), .objectToWorld = makeIdentity()},
      {.mesh = &propQuad, .material = whiteMat.get(), .objectToWorld = propXform},
  };

  const auto renderFrame = [&](RenderPath path, bool enableBaseBlend) {
    const PreparedLiveView prepared = pipeline.prepareLiveView(
        view, LiveViewPrepareInput{
                  .extent = kExtent,
                  .targetFormat = Format::Rgba8Unorm,
                  .renderPathRequest = path,
                  .camera = {.view = cam.view, .projection = proj, .worldMatrix = cam.world, .worldPosition = cam.position},
                  .hasEnvironment = true,
                  .hasDirectionalLight = true,
                  .drawItems = items,
                  .materialsAddedThisFrame = true,
                  .sceneGeneration = 2,
                  .enableDeferredPath = true,
              });
    if (path == RenderPath::Deferred) REQUIRE(prepared.deferredActive);
    std::optional<atlantis::renderer::DeferredTerrainBaseBlendInput> tbInput;
    if (enableBaseBlend) {
      atlantis::renderer::TerrainBaseBlendPushConstants push{};
      push.heightMinY = -2.0f;
      push.heightMaxY = 2.0f;
      push.boundsMinMaxXZ = {-4.0f, -4.0f, 4.0f, 4.0f};
      push.blendParams = {0.8f, 0.95f, 0.0f, 0.15f};
      tbInput.emplace(atlantis::renderer::DeferredTerrainBaseBlendInput{
          .pipeline = *tbPipe.value(),
          .heightMap = *tbHTex,
          .albedoMap = *tbATex,
          .linearSampler = *clampSampler.value(),
          .constants = push,
      });
    }
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    (void)pipeline.recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *cameraBuf.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = items,
            .shadowCasterDrawItems = items,
            .environmentLighting = &env,
            .finalColorState = ResourceState::TransferSource,
            .terrainBaseBlend = tbInput ? &*tbInput : nullptr,
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    return readbackTarget(*device, *target.value(), kExtent);
  };

  const auto [pGreenX, pGreenY] = projectToPixel(cam, proj, kExtent, {-2.5f, 0.0f, -2.5f});  // Layer 1 (Green)
  const auto [pCyanX, pCyanY] = projectToPixel(cam, proj, kExtent, {2.0f, 0.0f, -2.0f});     // Layer 5 (Cyan)
  const auto [pOrgX, pOrgY] = projectToPixel(cam, proj, kExtent, {2.0f, 0.0f, 2.0f});        // Layer 7 (Orange)
  const auto [pPropX, pPropY] = projectToPixel(cam, proj, kExtent, {-2.0f, 0.08f, 0.0f});    // White prop base

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto rgba = renderFrame(path, false);
    const auto qG = samplePixel(rgba, kExtent, pGreenX, pGreenY);
    const auto qC = samplePixel(rgba, kExtent, pCyanX, pCyanY);
    const auto qO = samplePixel(rgba, kExtent, pOrgX, pOrgY);
    CHECK(static_cast<int>(qG[1]) > static_cast<int>(qG[0]) + 60);  // Layer 1 green
    CHECK(static_cast<int>(qC[1]) > static_cast<int>(qC[0]) + 60);  // Layer 5 cyan (weight1!)
    CHECK(static_cast<int>(qC[2]) > static_cast<int>(qC[0]) + 60);
    CHECK(static_cast<int>(qO[0]) > static_cast<int>(qO[2]) + 80);  // Layer 7 orange (weight1!)
  }

  // Deferred TerrainBaseBlend: white prop at dh=0.08m shifts strongly green while orange terrain stays untouched!
  const auto noBlend = renderFrame(RenderPath::Deferred, false);
  const auto withBlend = renderFrame(RenderPath::Deferred, true);
  const auto propBefore = samplePixel(noBlend, kExtent, pPropX, pPropY);
  const auto propAfter = samplePixel(withBlend, kExtent, pPropX, pPropY);
  const auto terrBefore = samplePixel(noBlend, kExtent, pOrgX, pOrgY);
  const auto terrAfter = samplePixel(withBlend, kExtent, pOrgX, pOrgY);
  CHECK(static_cast<int>(propBefore[0]) > 140);  // bright white before
  CHECK(static_cast<int>(propAfter[1]) > static_cast<int>(propAfter[0]) + 35);  // grounded green after
  CHECK(std::abs(static_cast<int>(terrBefore[0]) - static_cast<int>(terrAfter[0])) <= 2);  // terrain skipped!
  CHECK(std::abs(static_cast<int>(terrBefore[1]) - static_cast<int>(terrAfter[1])) <= 2);

  view.retire();
  pipeline.shutdown();
  REQUIRE(device->waitIdle().isOk());
}
