// Spec 0281 / ADR 0318: headless real-GPU verification of the water surface RenderGraph pass
// under Fatal Vulkan Validation Layers (Forward & Deferred parity, Beer-Lambert depth absorption
// gradient, automatic shoreline foam, exact above-water terrain occlusion, animated ripple
// determinism, submerged Spec 0274 projected decals refracted beneath water, above-water
// transparent Blend meshes composited cleanly over water, and zero-water bit-identical output).

#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/projected_decals.h>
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
#include <span>
#include <string>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using atlantis::renderer::DecalBlendMode;
using atlantis::renderer::DecalGpuRecord;
using atlantis::renderer::DecalShape;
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
using atlantis::renderer::ProjectedDecalBatch;
using atlantis::renderer::ProjectedDecalPushConstants;
using atlantis::renderer::ProjectedDecalsInput;
using atlantis::renderer::RenderPath;
using atlantis::renderer::RenderPipelineShaderSet;
using atlantis::renderer::SceneRenderPipeline;
using atlantis::renderer::SceneRenderView;
using atlantis::renderer::ShaderPairBlob;
using atlantis::renderer::WaterSurfaceGpuRecord;
using atlantis::renderer::WaterSurfacePushConstants;
using atlantis::renderer::WaterSurfacesInput;
using atlantis::rhi::AddressMode;
using atlantis::rhi::Buffer;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::ColorBlendMode;
using atlantis::rhi::CullMode;
using atlantis::rhi::DepthFormat;
using atlantis::rhi::Device;
using atlantis::rhi::Extent2D;
using atlantis::rhi::Filter;
using atlantis::rhi::Format;
using atlantis::rhi::HdrColorTarget;
using atlantis::rhi::HdrFormat;
using atlantis::rhi::IndexType;
using atlantis::rhi::Pipeline;
using atlantis::rhi::ResourceState;
using atlantis::rhi::SampledTexture;
using atlantis::rhi::SampledTextureDimension;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::SampledTextureUploadRegion;
using atlantis::rhi::Sampler;
using atlantis::rhi::SpecializationConstant;
using atlantis::rhi::VertexAttributeFormat;
using atlantis::rhi::VertexInputLayout;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformBytes = 14704;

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

[[nodiscard]] std::array<float, 16> makeWaterSurfaceMatrix(std::array<float, 3> center, std::array<float, 2> halfExtents) {
  const float sx = halfExtents[0] * 2.0f;
  const float sz = halfExtents[1] * 2.0f;
  return {
      sx, 0.0f, 0.0f, 0.0f,
      0.0f, 1.0f, 0.0f, 0.0f,
      0.0f, 0.0f, sz, 0.0f,
      center[0], center[1], center[2], 1.0f,
  };
}

void fillDecalBox(DecalGpuRecord& rec, std::array<float, 3> center, std::array<float, 3> halfExtents) {
  const float sx = halfExtents[0] * 2.0f;
  const float sy = halfExtents[1] * 2.0f;
  const float sz = halfExtents[2] * 2.0f;
  rec.decalToWorld = {
      sx, 0.0f, 0.0f, 0.0f,
      0.0f, sy, 0.0f, 0.0f,
      0.0f, 0.0f, sz, 0.0f,
      center[0], center[1], center[2], 1.0f,
  };
  const float invSx = 1.0f / sx;
  const float invSy = 1.0f / sy;
  const float invSz = 1.0f / sz;
  rec.worldToDecal = {
      invSx, 0.0f, 0.0f, 0.0f,
      0.0f, invSy, 0.0f, 0.0f,
      0.0f, 0.0f, invSz, 0.0f,
      -center[0] * invSx, -center[1] * invSy, -center[2] * invSz, 1.0f,
  };
}

[[nodiscard]] Mesh makeMesh(Device& device, std::span<const PbrVertex> verts, std::span<const std::uint16_t> indices,
                            std::array<float, 3> minB, std::array<float, 3> maxB) {
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = verts.size_bytes()});
  REQUIRE(vb.isOk());
  std::memcpy(vb.value()->mappedData(), verts.data(), verts.size_bytes());
  auto ib = device.createBuffer(
      {.purpose = BufferPurpose::Index, .sizeBytes = indices.size_bytes(), .indexType = IndexType::Uint16});
  REQUIRE(ib.isOk());
  std::memcpy(ib.value()->mappedData(), indices.data(), indices.size_bytes());
  return Mesh(std::move(vb.value()), std::move(ib.value()), static_cast<std::uint32_t>(indices.size()),
              {(minB[0] + maxB[0]) * 0.5f, (minB[1] + maxB[1]) * 0.5f, (minB[2] + maxB[2]) * 0.5f},
              atlantis::renderer::MeshLocalBounds{minB, maxB});
}

// Coastal seabed sloping linearly from y = -2.2 at X = -6 to y = +2.2 at X = +6 (crosses water y = 0 at X = 0).
[[nodiscard]] Mesh createCoastalSlopeMesh(Device& device) {
  const float slope = 2.2f / 6.0f;
  const float invLen = 1.0f / std::sqrt(slope * slope + 1.0f);
  const float nx = -slope * invLen;
  const float ny = invLen;
  const std::array<PbrVertex, 4> verts{{
      {{-6.0f, -2.2f, 5.0f}, {0.0f, 1.0f}, {nx, ny, 0.0f}, {ny, -nx, 0.0f, 1.0f}},
      {{6.0f, 2.2f, 5.0f}, {1.0f, 1.0f}, {nx, ny, 0.0f}, {ny, -nx, 0.0f, 1.0f}},
      {{6.0f, 2.2f, -5.0f}, {1.0f, 0.0f}, {nx, ny, 0.0f}, {ny, -nx, 0.0f, 1.0f}},
      {{-6.0f, -2.2f, -5.0f}, {0.0f, 0.0f}, {nx, ny, 0.0f}, {ny, -nx, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  return makeMesh(device, verts, indices, {-6.0f, -2.2f, -5.0f}, {6.0f, 2.2f, 5.0f});
}

[[nodiscard]] Mesh createHorizontalQuadMesh(Device& device, float minX, float maxX, float minZ, float maxZ, float y) {
  const std::array<PbrVertex, 4> verts{{
      {{minX, y, maxZ}, {0.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{maxX, y, maxZ}, {1.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{maxX, y, minZ}, {1.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{minX, y, minZ}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  return makeMesh(device, verts, indices, {minX, y, minZ}, {maxX, y, maxZ});
}

[[nodiscard]] Mesh createVerticalWallMesh(Device& device, float minX, float maxX, float minY, float maxY, float z) {
  const std::array<PbrVertex, 4> verts{{
      {{minX, minY, z}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{maxX, minY, z}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{maxX, maxY, z}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{minX, maxY, z}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  return makeMesh(device, verts, indices, {minX, minY, z - 0.05f}, {maxX, maxY, z + 0.05f});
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

void writeCameraAndLightUniform(Buffer& cameraBuf, Buffer& shadowLightBuf, const CameraRig& cam,
                                const std::array<float, 16>& proj, const std::array<float, 16>& lightView,
                                const std::array<float, 16>& lightProj) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  std::memcpy(dst + 0, cam.view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  const std::uint32_t dirCount = 1;
  std::memcpy(dst + 128, &dirCount, 4);
  const std::array<float, 8> dirLight{0.25f, -0.92f, -0.30f, 0.0f, 1.0f, 0.98f, 0.95f, 2.4f};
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
  const float ndcX = c[0] / c[3];
  const float ndcY = c[1] / c[3];
  const float fx = (ndcX * 0.5f + 0.5f) * static_cast<float>(ext.width);
  const float fy = (ndcY * 0.5f + 0.5f) * static_cast<float>(ext.height);
  const auto px = static_cast<std::uint32_t>(std::clamp(static_cast<int>(std::floor(fx)), 0, static_cast<int>(ext.width) - 1));
  const auto py = static_cast<std::uint32_t>(std::clamp(static_cast<int>(std::floor(fy)), 0, static_cast<int>(ext.height) - 1));
  return {px, py};
}

struct WaterGpuFixture {
  std::unique_ptr<Device> device;
  std::optional<SceneRenderPipeline> pipeline;
  SceneRenderView view;
  std::unique_ptr<atlantis::rhi::OffscreenTarget> offscreen;
  std::unique_ptr<Buffer> cameraBuf;
  std::unique_ptr<Sampler> matSampler;
  std::unique_ptr<SampledTexture> sandTex;
  std::unique_ptr<SampledTexture> flatNormalTex;
  std::unique_ptr<SampledTexture> whiteTex;
  std::unique_ptr<SampledTexture> fallbackEnvCube;
  std::unique_ptr<SampledTexture> goldEnvCube;
  std::unique_ptr<SampledTexture> dfgLutTex;
  std::unique_ptr<Material> opaqueMat;
  std::unique_ptr<Material> brightRedMat;
  std::unique_ptr<Material> transparentGreenMat;

  // Shared copy + water GPU resources
  std::unique_ptr<HdrColorTarget> waterHdr;
  std::unique_ptr<HdrColorTarget> blendContHdr;
  std::unique_ptr<Pipeline> copyPipeline;
  std::unique_ptr<Pipeline> blendCopyPipeline;
  std::unique_ptr<Pipeline> waterPipeline;
  std::unique_ptr<Sampler> nearestSampler;
  std::unique_ptr<Sampler> linearClampSampler;
  std::unique_ptr<Buffer> gridVb;
  std::unique_ptr<Buffer> gridIb;
  std::unique_ptr<Buffer> waterSsbo;

  // Optional Spec 0274 projected decal GPU resources for combined decal + water + transparent verification
  std::unique_ptr<HdrColorTarget> decalHdr;
  std::unique_ptr<Pipeline> decalCopyPipeline;
  std::unique_ptr<Pipeline> decalAlphaPipeline;
  std::unique_ptr<Pipeline> decalAdditivePipeline;
  std::unique_ptr<Buffer> cubeVb;
  std::unique_ptr<Buffer> cubeIb;
  std::unique_ptr<Buffer> decalSsbo;

  static constexpr Extent2D kExtent{256, 256};

  void init(const char* appName) {
    auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
    REQUIRE(manifestRes.isOk());
    const ShaderManifest& manifest = manifestRes.value();

    auto deviceRes = atlantis::vulkan_backend::createDevice(
        {.applicationName = appName, .enableValidationLayers = true});
    REQUIRE(deviceRes.isOk());
    device = std::move(deviceRes.value());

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
    pipeline.emplace(std::move(pipelineRes.value()));
    auto outPipe = pipeline->createOutputTransformPipeline(Format::Rgba8Unorm);
    REQUIRE(outPipe != nullptr);
    pipeline->commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

    pipeline->ensureLiveAttachments(view, kExtent, false, std::nullopt, false);
    offscreen = [&] {
      auto r = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
    cameraBuf = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
    matSampler = [&] {
      auto r = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();

    const std::array<std::uint8_t, 4> sandPx{142, 130, 108, 255};
    const std::array<std::uint8_t, 4> normalPx{128, 128, 255, 255};
    const std::array<std::uint8_t, 4> whitePx{255, 255, 255, 255};
    sandTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, sandPx);
    flatNormalTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, normalPx);
    whiteTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, whitePx);
    fallbackEnvCube = uploadSolidCubemap(*device, {0, 0, 0, 255});
    goldEnvCube = uploadSolidCubemap(*device, {245, 195, 75, 255});
    const std::array<std::uint8_t, 4> dfgPx{220, 40, 0, 255};
    dfgLutTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, dfgPx);

    auto makeOpaquePipe = [&]() {
      auto p = device->createPipeline({
          .vertexShader = {pipeline->shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                           pipeline->shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
          .fragmentShader = {pipeline->shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                             pipeline->shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
          .vertexInputLayout = pbrNormalMapLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .depthFormat = DepthFormat::D32Sfloat,
          .pushConstantSizeBytes = 128,
          .sampledTextureBindingCount = 4,
      });
      REQUIRE(p.isOk());
      return std::move(p.value());
    };
    opaqueMat = std::make_unique<Material>(
        makeOpaquePipe(), MaterialPushConstantLayout::PbrDirectLit, sandTex.get(), matSampler.get(),
        std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.88f, MaterialEnvironmentBinding::None,
        flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());
    brightRedMat = std::make_unique<Material>(
        makeOpaquePipe(), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(), matSampler.get(),
        std::array<float, 4>{1.0f, 0.08f, 0.05f, 1.0f}, 0.0f, 0.85f, MaterialEnvironmentBinding::None,
        flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{2.4f, 0.08f, 0.04f}, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());

    auto transPipe = device->createPipeline({
        .vertexShader = {pipeline->shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                         pipeline->shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
        .fragmentShader = {pipeline->shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                           pipeline->shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
        .vertexInputLayout = pbrNormalMapLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 4,
        .depthWriteEnabled = false,
        .colorBlendMode = ColorBlendMode::AlphaBlend,
    });
    REQUIRE(transPipe.isOk());
    transparentGreenMat = std::make_unique<Material>(
        std::move(transPipe.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(), matSampler.get(),
        std::array<float, 4>{0.15f, 1.25f, 0.10f, 0.72f}, 0.0f, 0.40f, MaterialEnvironmentBinding::None,
        flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Blend, 0.0f, whiteTex.get());

    waterHdr = [&] {
      auto r = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
    blendContHdr = [&] {
      auto r = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
    decalHdr = [&] {
      auto r = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
    nearestSampler = [&] {
      auto r = device->createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
    linearClampSampler = [&] {
      auto r = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();

    const auto copyVert = readSpirv(*manifest.resolveVertexSpirv("temporal_antialiasing/composite"));
    const auto copyFrag = readSpirv(*manifest.resolveFragmentSpirv("temporal_antialiasing/composite"));
    const std::array<SpecializationConstant, 1> exactLoadSpec{SpecializationConstant{.constantId = 0, .value = 1U}};
    const auto makeExactCopyPipe = [&]() {
      auto r = device->createPipeline({
          .vertexShader = {copyVert.data(), copyVert.size()},
          .fragmentShader = {copyFrag.data(), copyFrag.size()},
          .vertexInputLayout = fullscreenLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .pushConstantSizeBytes = 0,
          .sampledTextureBindingCount = 1,
          .hasCameraUniformBinding = false,
          .hasDepthAttachment = false,
          .depthWriteEnabled = false,
          .depthTestEnabled = false,
          .fragmentSpecializationConstants = exactLoadSpec,
      });
      REQUIRE(r.isOk());
      return std::move(r.value());
    };
    copyPipeline = makeExactCopyPipe();
    decalCopyPipeline = makeExactCopyPipe();
    blendCopyPipeline = [&] {
      auto r = device->createPipeline({
          .vertexShader = {copyVert.data(), copyVert.size()},
          .fragmentShader = {copyFrag.data(), copyFrag.size()},
          .vertexInputLayout = fullscreenLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .depthFormat = DepthFormat::D32Sfloat,
          .pushConstantSizeBytes = 0,
          .sampledTextureBindingCount = 1,
          .hasCameraUniformBinding = false,
          .hasDepthAttachment = true,
          .depthWriteEnabled = false,
          .depthTestEnabled = false,
          .fragmentSpecializationConstants = exactLoadSpec,
      });
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();

    const auto waterVert = readSpirv(*manifest.resolveVertexSpirv("water_surface"));
    const auto waterFrag = readSpirv(*manifest.resolveFragmentSpirv("water_surface"));
    waterPipeline = [&] {
      auto r = device->createPipeline({
          .vertexShader = {waterVert.data(), waterVert.size()},
          .fragmentShader = {waterFrag.data(), waterFrag.size()},
          .vertexInputLayout = atlantis::renderer::waterSurfaceVertexInputLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .pushConstantSizeBytes = sizeof(WaterSurfacePushConstants),
          .sampledTextureBindingCount = 3,
          .hasCameraUniformBinding = true,
          .hasDepthAttachment = false,
          .depthWriteEnabled = false,
          .depthTestEnabled = false,
          .colorBlendMode = ColorBlendMode::AlphaBlend,
          .cullMode = CullMode::None,
          .hasVertexStorageBuffer = true,
          .fragmentStorageBufferCount = 1,
      });
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();

    const auto gridVerts = atlantis::renderer::waterSurfaceGridVertices();
    const auto gridIndices = atlantis::renderer::waterSurfaceGridIndices();
    gridVb = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = gridVerts.size() * sizeof(float)});
      REQUIRE(r.isOk());
      std::memcpy(r.value()->mappedData(), gridVerts.data(), gridVerts.size() * sizeof(float));
      return std::move(r.value());
    }();
    gridIb = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Index,
                                     .sizeBytes = gridIndices.size() * sizeof(std::uint16_t),
                                     .indexType = IndexType::Uint16});
      REQUIRE(r.isOk());
      std::memcpy(r.value()->mappedData(), gridIndices.data(), gridIndices.size() * sizeof(std::uint16_t));
      return std::move(r.value());
    }();
    waterSsbo = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Storage, .sizeBytes = sizeof(WaterSurfaceGpuRecord) * 16U});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();

    // Spec 0274 projected decals for combined submerged-decal + water verification
    const auto decalVert = readSpirv(*manifest.resolveVertexSpirv("projected_decal"));
    const auto decalFrag = readSpirv(*manifest.resolveFragmentSpirv("projected_decal"));
    const auto makeDecalPipe = [&](ColorBlendMode blendMode) {
      auto r = device->createPipeline({
          .vertexShader = {decalVert.data(), decalVert.size()},
          .fragmentShader = {decalFrag.data(), decalFrag.size()},
          .vertexInputLayout = atlantis::renderer::projectedDecalVertexInputLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .pushConstantSizeBytes = sizeof(ProjectedDecalPushConstants),
          .sampledTextureBindingCount = 2,
          .hasCameraUniformBinding = true,
          .hasDepthAttachment = false,
          .depthWriteEnabled = false,
          .depthTestEnabled = false,
          .colorBlendMode = blendMode,
          .cullMode = CullMode::Front,
          .hasVertexStorageBuffer = true,
          .fragmentStorageBufferCount = 1,
      });
      REQUIRE(r.isOk());
      return std::move(r.value());
    };
    decalAlphaPipeline = makeDecalPipe(ColorBlendMode::AlphaBlend);
    decalAdditivePipeline = makeDecalPipe(ColorBlendMode::Additive);

    const auto cVerts = atlantis::renderer::projectedDecalCubeVertices();
    const auto cIdx = atlantis::renderer::projectedDecalCubeIndices();
    cubeVb = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(cVerts)});
      REQUIRE(r.isOk());
      std::memcpy(r.value()->mappedData(), cVerts.data(), sizeof(cVerts));
      return std::move(r.value());
    }();
    cubeIb = [&] {
      auto r = device->createBuffer(
          {.purpose = BufferPurpose::Index, .sizeBytes = sizeof(cIdx), .indexType = IndexType::Uint16});
      REQUIRE(r.isOk());
      std::memcpy(r.value()->mappedData(), cIdx.data(), sizeof(cIdx));
      return std::move(r.value());
    }();
    decalSsbo = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Storage, .sizeBytes = sizeof(DecalGpuRecord) * 8U});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
  }

  struct RenderResult {
    std::vector<std::uint8_t> rgba;
    std::uint32_t mainPassDrawCalls = 0;
  };

  RenderResult render(RenderPath path, const CameraRig& cam, const std::array<float, 16>& proj,
                      std::vector<DrawItem> items, std::span<const WaterSurfaceGpuRecord> waterRecords,
                      bool passEmptyWaterStruct = false, std::span<const DecalGpuRecord> decalRecords = {},
                      std::span<const ProjectedDecalBatch> decalBatches = {},
                      const EnvironmentLighting* environmentLighting = nullptr) {
    const auto lightView = makeLookAt({4.0f, 12.0f, 4.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}).view;
    const auto lightProj = makeOrtho(10.0f, 10.0f, 1.0f, 30.0f);
    writeCameraAndLightUniform(*cameraBuf, pipeline->shadowLightSpaceBuffer(), cam, proj, lightView, lightProj);

    if (!waterRecords.empty()) {
      std::memcpy(waterSsbo->mappedData(), waterRecords.data(), waterRecords.size_bytes());
    }
    if (!decalRecords.empty()) {
      std::memcpy(decalSsbo->mappedData(), decalRecords.data(), decalRecords.size_bytes());
    }

    const bool hasWater = !waterRecords.empty();
    const bool hasDecals = !decalBatches.empty();
    const PreparedLiveView prepared = pipeline->prepareLiveView(
        view,
        LiveViewPrepareInput{
            .extent = kExtent,
            .targetFormat = Format::Rgba8Unorm,
            .renderPathRequest = path,
            .camera = {.view = cam.view, .projection = proj, .worldMatrix = cam.world, .worldPosition = cam.position},
            .hasEnvironment = (environmentLighting != nullptr),
            .hasDirectionalLight = true,
            .drawItems = items,
            .materialsAddedThisFrame = true,
            .sceneGeneration = 1,
            .enableDeferredPath = (path == RenderPath::Deferred),
            .preserveSampleableDepth = (hasWater || hasDecals),
        });
    if (path == RenderPath::Deferred) {
      REQUIRE(prepared.deferredActive);
    }

    const auto invRelProj = atlantis::renderer::inverseRelativeProjection(cam.view, proj);
    const std::array<float, 2> invExt{1.0f / static_cast<float>(kExtent.width),
                                      1.0f / static_cast<float>(kExtent.height)};

    std::optional<WaterSurfacesInput> waterInput;
    if (hasWater || passEmptyWaterStruct) {
      waterInput.emplace(WaterSurfacesInput{
          .hdrTarget = *waterHdr,
          .blendContinuation = blendContHdr.get(),
          .copyPipeline = *copyPipeline,
          .blendCopyPipeline = blendCopyPipeline.get(),
          .waterPipeline = *waterPipeline,
          .linearSampler = *linearClampSampler,
          .depthSampler = *nearestSampler,
          .gridVertexBuffer = *gridVb,
          .gridIndexBuffer = *gridIb,
          .instanceStorageBuffer = *waterSsbo,
          .fallbackEnvironmentCube = fallbackEnvCube.get(),
          .fallbackEnvironmentSampler = linearClampSampler.get(),
          .pushConstants =
              WaterSurfacePushConstants{
                  .inverseRelativeProjection = invRelProj,
                  .inverseExtent = invExt,
                  .firstInstance = 0,
                  .flags = 0,
              },
          .instanceCount = static_cast<std::uint32_t>(waterRecords.size()),
      });
    }

    std::optional<ProjectedDecalsInput> decalsInput;
    if (hasDecals) {
      decalsInput.emplace(ProjectedDecalsInput{
          .hdrTarget = *decalHdr,
          .blendContinuation = hasWater ? nullptr : blendContHdr.get(),
          .copyPipeline = *decalCopyPipeline,
          .blendCopyPipeline = hasWater ? nullptr : blendCopyPipeline.get(),
          .alphaPipeline = *decalAlphaPipeline,
          .additivePipeline = *decalAdditivePipeline,
          .depthSampler = *nearestSampler,
          .defaultWhiteTexture = *whiteTex,
          .defaultSampler = *linearClampSampler,
          .cubeVertexBuffer = *cubeVb,
          .cubeIndexBuffer = *cubeIb,
          .instanceStorageBuffer = *decalSsbo,
          .pushConstants =
              ProjectedDecalPushConstants{
                  .inverseRelativeProjection = invRelProj,
                  .inverseExtent = invExt,
                  .firstInstance = 0,
                  .flags = 0,
              },
          .batches = decalBatches,
      });
    }

    auto target = offscreen->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = pipeline->recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *cameraBuf,
            .outputTransformPipeline = *pipeline->outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = items,
            .shadowCasterDrawItems = items,
            .environmentLighting = environmentLighting,
            .finalColorState = ResourceState::TransferSource,
            .projectedDecals = decalsInput ? &*decalsInput : nullptr,
            .waterSurfaces = waterInput ? &*waterInput : nullptr,
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    return {.rgba = readbackTarget(*device, *target.value(), kExtent),
            .mainPassDrawCalls = end.stats.mainPassDrawCalls};
  }

  void shutdown() {
    view.retire();
    if (pipeline) pipeline->shutdown();
    if (device) REQUIRE(device->waitIdle().isOk());
  }
};

}  // namespace

TEST_CASE("Spec 0281: Water surface renders depth absorption, shoreline foam, exact occlusion, and zero-water identity on Forward and Deferred",
          "[vulkan_backend][gpu][water_surface]") {
  WaterGpuFixture fx;
  fx.init("Atlantis Water Surface Depth Foam GPU Test");

  Mesh seabedMesh = createCoastalSlopeMesh(*fx.device);
  const std::vector<DrawItem> items{
      {.mesh = &seabedMesh, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};

  const CameraRig cam = makeLookAt({0.0f, 4.6f, 6.2f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.90f, 1.0f, 0.2f, 40.0f);

  WaterSurfaceGpuRecord water{};
  water.surfaceToWorld = makeWaterSurfaceMatrix({0.0f, 0.0f, 0.0f}, {6.0f, 5.0f});
  water.shallowColorAndDepth = {0.06f, 0.68f, 0.74f, 0.85f};
  water.deepColorAndOpacity = {0.01f, 0.05f, 0.16f, 0.96f};
  water.foamColorAndIntensity = {0.95f, 0.96f, 0.98f, 1.15f};
  water.absorptionAndFoam = {1.35f, 0.48f, 0.45f, 2.0f};
  water.waveParams = {0.35f, 0.20f, 1.0f, 0.0f};
  water.flowAndOptics = {0.0f, -1.0f, 0.012f, 0.02f};
  water.lightingAndTime = {0.08f, 1.0f, 1.25f, 0.04f};
  const std::array<WaterSurfaceGpuRecord, 1> waters{water};

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto base = fx.render(path, cam, proj, items, {});

    // Zero-water struct with instanceCount == 0 must be bit-identical and issue zero extra draws.
    const auto emptyStruct = fx.render(path, cam, proj, items, {}, true);
    CHECK(emptyStruct.rgba == base.rgba);
    CHECK(emptyStruct.mainPassDrawCalls == base.mainPassDrawCalls);

    const auto withWater = fx.render(path, cam, proj, items, waters);
    CHECK(withWater.mainPassDrawCalls == base.mainPassDrawCalls + 1U);

    // 1. Above-water terrain on right (X = +2.5, y = +0.917) must be strictly occluded (matches bare base render).
    const auto [dryX, dryY] = projectToPixel(cam, proj, WaterGpuFixture::kExtent, {2.5f, 2.2f * (2.5f / 6.0f), 0.0f});
    const auto dryWaterPx = samplePixel(withWater.rgba, WaterGpuFixture::kExtent, dryX, dryY);
    const auto dryBasePx = samplePixel(base.rgba, WaterGpuFixture::kExtent, dryX, dryY);
    CHECK(dryWaterPx == dryBasePx);

    // 2. Deep water at X = -4.2 (waterDepth = 1.54 m) vs shallow turquoise water at X = -1.7 (waterDepth = 0.62 m):
    //    both must shift noticeably cooler/bluer than bare sand, and shallow water must be brighter in green than deep.
    const auto [deepX, deepY] = projectToPixel(cam, proj, WaterGpuFixture::kExtent, {-4.2f, 0.0f, 0.0f});
    const auto [shallowX, shallowY] = projectToPixel(cam, proj, WaterGpuFixture::kExtent, {-1.7f, 0.0f, 0.0f});
    const auto deepPx = samplePixel(withWater.rgba, WaterGpuFixture::kExtent, deepX, deepY);
    const auto shallowPx = samplePixel(withWater.rgba, WaterGpuFixture::kExtent, shallowX, shallowY);
    const auto deepBasePx = samplePixel(base.rgba, WaterGpuFixture::kExtent, deepX, deepY);
    CHECK(static_cast<int>(deepPx[2]) > static_cast<int>(deepPx[0]) + 20);
    CHECK(static_cast<int>(deepPx[0]) + 25 < static_cast<int>(deepBasePx[0]));
    CHECK(static_cast<int>(shallowPx[1]) > static_cast<int>(deepPx[1]) + 20);

    // 3. Automatic shoreline foam along shallow contact band (X in [-0.45, -0.15], waterDepth in [0.055, 0.165 m]):
    //    peak red luminance in the foam band must significantly exceed deep and shallow water red channels.
    int maxFoamRed = 0;
    for (float xShore = -0.42f; xShore <= -0.14f; xShore += 0.04f) {
      for (float zShore = -0.6f; zShore <= 0.6f; zShore += 0.4f) {
        const auto [fxPx, fyPx] = projectToPixel(cam, proj, WaterGpuFixture::kExtent, {xShore, 0.0f, zShore});
        const auto px = samplePixel(withWater.rgba, WaterGpuFixture::kExtent, fxPx, fyPx);
        maxFoamRed = std::max(maxFoamRed, static_cast<int>(px[0]));
      }
    }
    CHECK(maxFoamRed > static_cast<int>(shallowPx[0]) + 35);
    CHECK(maxFoamRed > static_cast<int>(deepPx[0]) + 60);
  }

  fx.shutdown();
}

TEST_CASE("Spec 0281: Water ripples animate across timeSeconds and remain bit-deterministic for identical inputs",
          "[vulkan_backend][gpu][water_surface]") {
  WaterGpuFixture fx;
  fx.init("Atlantis Water Surface Ripple Determinism GPU Test");

  Mesh seabedMesh = createHorizontalQuadMesh(*fx.device, -6.0f, 6.0f, -6.0f, 6.0f, -1.2f);
  const std::vector<DrawItem> items{
      {.mesh = &seabedMesh, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};

  const CameraRig cam = makeLookAt({0.0f, 3.8f, 5.4f}, {0.0f, 0.0f, -0.5f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.90f, 1.0f, 0.2f, 40.0f);

  WaterSurfaceGpuRecord water{};
  water.surfaceToWorld = makeWaterSurfaceMatrix({0.0f, 0.0f, 0.0f}, {6.0f, 6.0f});
  water.shallowColorAndDepth = {0.08f, 0.36f, 0.40f, 1.4f};
  water.deepColorAndOpacity = {0.02f, 0.09f, 0.16f, 0.95f};
  water.foamColorAndIntensity = {0.85f, 0.90f, 0.94f, 0.85f};
  water.absorptionAndFoam = {0.72f, 0.65f, 0.40f, 2.2f};
  water.waveParams = {0.55f, 0.42f, 1.40f, 0.04f};
  water.flowAndOptics = {0.2f, -0.98f, 0.020f, 0.03f};
  water.lightingAndTime = {0.07f, 1.65f, 0.0f, 0.10f};

  const auto frameT0 = fx.render(RenderPath::Forward, cam, proj, items, std::span(&water, 1));
  water.lightingAndTime[2] = 2.5f;
  const auto frameT25a = fx.render(RenderPath::Forward, cam, proj, items, std::span(&water, 1));
  const auto frameT25b = fx.render(RenderPath::Forward, cam, proj, items, std::span(&water, 1));

  CHECK(frameT25a.rgba == frameT25b.rgba);

  std::size_t diffPixels = 0;
  for (std::size_t i = 0; i < frameT0.rgba.size(); i += 4) {
    if (std::abs(static_cast<int>(frameT0.rgba[i]) - static_cast<int>(frameT25a.rgba[i])) > 2 ||
        std::abs(static_cast<int>(frameT0.rgba[i + 1]) - static_cast<int>(frameT25a.rgba[i + 1])) > 2 ||
        std::abs(static_cast<int>(frameT0.rgba[i + 2]) - static_cast<int>(frameT25a.rgba[i + 2])) > 2) {
      ++diffPixels;
    }
  }
  CHECK(diffPixels > 500U);

  fx.shutdown();
}

TEST_CASE("Spec 0281: Submerged projected decals tint beneath water while above-water transparent meshes composite cleanly over water on Forward and Deferred",
          "[vulkan_backend][gpu][water_surface]") {
  WaterGpuFixture fx;
  fx.init("Atlantis Water Decal Transparent Ordering GPU Test");

  Mesh seabedMesh = createHorizontalQuadMesh(*fx.device, -6.0f, 6.0f, -6.0f, 6.0f, -0.55f);
  Mesh aboveWaterTransQuad = createHorizontalQuadMesh(*fx.device, 0.2f, 3.6f, -2.5f, 2.5f, 0.65f);

  const std::vector<DrawItem> opaqueOnly{
      {.mesh = &seabedMesh, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};
  const std::vector<DrawItem> opaquePlusTrans{
      {.mesh = &seabedMesh, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()},
      {.mesh = &aboveWaterTransQuad, .material = fx.transparentGreenMat.get(), .objectToWorld = makeIdentity()}};

  const CameraRig cam = makeLookAt({0.0f, 5.2f, 5.2f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  // Translucent shallow water at y = 0.0 covering entire seabed (foam off so submerged red decal reads cleanly).
  WaterSurfaceGpuRecord water{};
  water.surfaceToWorld = makeWaterSurfaceMatrix({0.0f, 0.0f, 0.0f}, {6.0f, 6.0f});
  water.shallowColorAndDepth = {0.06f, 0.35f, 0.55f, 2.0f};
  water.deepColorAndOpacity = {0.02f, 0.08f, 0.22f, 0.92f};
  water.foamColorAndIntensity = {0.9f, 0.9f, 0.9f, 0.0f};
  water.absorptionAndFoam = {0.42f, 0.2f, 0.4f, 1.0f};
  water.waveParams = {0.25f, 0.05f, 0.5f, 0.0f};
  water.flowAndOptics = {0.0f, -1.0f, 0.005f, 0.02f};
  water.lightingAndTime = {0.10f, 0.25f, 0.0f, 0.05f};
  const std::array<WaterSurfaceGpuRecord, 1> waters{water};

  // Bright red Spec 0274 projected decal on the seabed at X = -1.6, y = -0.55 (submerged under water!).
  DecalGpuRecord decal{};
  fillDecalBox(decal, {-1.6f, -0.55f, 0.0f}, {1.2f, 0.8f, 1.2f});
  decal.color = {2.8f, 0.05f, 0.05f, 0.95f};
  decal.shapeParams = {static_cast<float>(DecalShape::Quad), 0.0f, 0.0f, 0.0f};
  decal.fadeAndUv = {0.25f, 0.05f, 1.0f, 1.0f};
  const std::array<DecalGpuRecord, 1> decals{decal};
  const std::array<ProjectedDecalBatch, 1> decalBatches{{
      {.firstInstance = 0, .instanceCount = 1, .blendMode = DecalBlendMode::AlphaBlend},
  }};

  const auto [subDecalX, subDecalY] = projectToPixel(cam, proj, WaterGpuFixture::kExtent, {-1.6f, 0.0f, 0.0f});
  const auto [aboveQuadX, aboveQuadY] = projectToPixel(cam, proj, WaterGpuFixture::kExtent, {1.8f, 0.65f, 0.0f});

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto decalDry = fx.render(path, cam, proj, opaqueOnly, {}, false, decals, decalBatches);
    const auto waterOnly = fx.render(path, cam, proj, opaqueOnly, waters);
    const auto combined = fx.render(path, cam, proj, opaquePlusTrans, waters, false, decals, decalBatches);

    // 1. Submerged decal visibly reddens the water over (-1.6, -0.55, 0) while water cools/absorbs it vs dry decal.
    const auto drySubPx = samplePixel(decalDry.rgba, WaterGpuFixture::kExtent, subDecalX, subDecalY);
    const auto waterNoDecalPx = samplePixel(waterOnly.rgba, WaterGpuFixture::kExtent, subDecalX, subDecalY);
    const auto combinedSubPx = samplePixel(combined.rgba, WaterGpuFixture::kExtent, subDecalX, subDecalY);
    CHECK(static_cast<int>(combinedSubPx[0]) > static_cast<int>(waterNoDecalPx[0]) + 25);
    CHECK(static_cast<int>(combinedSubPx[2]) > static_cast<int>(drySubPx[2]) + 15);

    // 2. Above-water green Blend quad at (+1.8, +0.65, 0) composites cleanly OVER the water surface!
    const auto waterAtQuadPx = samplePixel(waterOnly.rgba, WaterGpuFixture::kExtent, aboveQuadX, aboveQuadY);
    const auto combinedQuadPx = samplePixel(combined.rgba, WaterGpuFixture::kExtent, aboveQuadX, aboveQuadY);
    CHECK(static_cast<int>(combinedQuadPx[1]) > static_cast<int>(waterAtQuadPx[1]) + 35);
    CHECK(static_cast<int>(combinedQuadPx[1]) > static_cast<int>(combinedQuadPx[2]) + 30);
  }

  fx.shutdown();
}

TEST_CASE("Spec 0314: Water surface inline SSR reflects overhead pillar, ignores submerged riverbed, and falls back to IBL cubemap",
          "[vulkan_backend][gpu][water_surface][spec0314]") {
  WaterGpuFixture fx;
  fx.init("Atlantis Water Surface SSR IBL GPU Test");

  Mesh seabedMesh = createHorizontalQuadMesh(*fx.device, -10.0f, 10.0f, -10.0f, 10.0f, -1.6f);
  // Bright emissive red vertical pillar rising above water at Z = -2.2, X in [-1.2, +1.2], Y in [0.1, 3.2].
  Mesh pillarWall = createVerticalWallMesh(*fx.device, -1.2f, 1.2f, 0.1f, 3.2f, -2.2f);
  // Bright red slab resting on the submerged riverbed at Y = -1.5, X in [+2.4, +4.4] (must NOT false-reflect via SSR).
  Mesh submergedRedSlab = createHorizontalQuadMesh(*fx.device, 2.4f, 4.4f, -0.4f, 2.0f, -1.5f);

  const std::vector<DrawItem> items{
      {.mesh = &seabedMesh, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()},
      {.mesh = &pillarWall, .material = fx.brightRedMat.get(), .objectToWorld = makeIdentity()},
      {.mesh = &submergedRedSlab, .material = fx.brightRedMat.get(), .objectToWorld = makeIdentity()},
  };

  // Grazing view across water toward the pillar at Z = -2.2: reflection from (0, 0, +0.8) hits pillar at Y ~= +1.5.
  const CameraRig cam = makeLookAt({0.0f, 2.2f, 5.2f}, {0.0f, 0.5f, -1.5f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.90f, 1.0f, 0.2f, 60.0f);

  WaterSurfaceGpuRecord legacyWater{};
  legacyWater.surfaceToWorld = makeWaterSurfaceMatrix({0.0f, 0.0f, 0.0f}, {9.0f, 9.0f});
  legacyWater.shallowColorAndDepth = {0.04f, 0.12f, 0.16f, 0.6f};
  legacyWater.deepColorAndOpacity = {0.01f, 0.04f, 0.08f, 0.99f};
  legacyWater.foamColorAndIntensity = {0.85f, 0.90f, 0.92f, 0.0f};
  legacyWater.absorptionAndFoam = {3.2f, 0.2f, 0.4f, 1.0f};
  legacyWater.waveParams = {0.25f, 0.02f, 0.8f, 0.0f};
  legacyWater.flowAndOptics = {0.0f, -1.0f, 0.005f, 0.45f};
  legacyWater.lightingAndTime = {0.04f, 0.2f, 1.0f, 0.05f};
  legacyWater.reflectionParams = {0.0f, 60.0f, 1.2f, 0.15f};

  WaterSurfaceGpuRecord ssrWater = legacyWater;
  ssrWater.reflectionParams = {1.0f, 60.0f, 1.2f, 0.15f};

  const EnvironmentLighting goldEnv{
      .prefilteredEnvironment = *fx.goldEnvCube,
      .environmentSampler = *fx.linearClampSampler,
      .dfgLut = *fx.dfgLutTex,
      .dfgSampler = *fx.linearClampSampler,
  };

  const auto [reflX, reflY] = projectToPixel(cam, proj, WaterGpuFixture::kExtent, {0.0f, 0.0f, 0.8f});
  const auto [openX, openY] = projectToPixel(cam, proj, WaterGpuFixture::kExtent, {-3.4f, 0.0f, 0.8f});
  const auto [subX, subY] = projectToPixel(cam, proj, WaterGpuFixture::kExtent, {3.4f, 0.0f, 0.8f});

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto legacyImg = fx.render(path, cam, proj, items, std::span(&legacyWater, 1));
    const auto ssrNoEnvImg = fx.render(path, cam, proj, items, std::span(&ssrWater, 1));
    const auto ssrGoldEnvImg =
        fx.render(path, cam, proj, items, std::span(&ssrWater, 1), false, {}, {}, &goldEnv);

    // 1. Overhead bright red pillar reflects strongly onto the water pixel at (0, 0, +0.8) only when SSR is active.
    const auto legacyReflPx = samplePixel(legacyImg.rgba, WaterGpuFixture::kExtent, reflX, reflY);
    const auto ssrReflPx = samplePixel(ssrNoEnvImg.rgba, WaterGpuFixture::kExtent, reflX, reflY);
    CHECK(static_cast<int>(ssrReflPx[0]) > static_cast<int>(legacyReflPx[0]) + 45);
    CHECK(static_cast<int>(ssrReflPx[0]) > static_cast<int>(ssrReflPx[2]) + 20);

    // 2. Submerged red slab on riverbed beneath deep opaque water must NOT false-reflect onto the water surface.
    const auto ssrSubPx = samplePixel(ssrNoEnvImg.rgba, WaterGpuFixture::kExtent, subX, subY);
    CHECK(static_cast<int>(ssrSubPx[0]) < static_cast<int>(ssrReflPx[0]) - 40);

    // 3. Open water pixels missing SSR geometry reflect the prefiltered gold environment cubemap when bound.
    const auto openNoEnvPx = samplePixel(ssrNoEnvImg.rgba, WaterGpuFixture::kExtent, openX, openY);
    const auto openGoldEnvPx = samplePixel(ssrGoldEnvImg.rgba, WaterGpuFixture::kExtent, openX, openY);
    CHECK(static_cast<int>(openGoldEnvPx[0]) > static_cast<int>(openNoEnvPx[0]) + 40);
    CHECK(static_cast<int>(openGoldEnvPx[1]) > static_cast<int>(openNoEnvPx[1]) + 25);
  }

  fx.shutdown();
}
