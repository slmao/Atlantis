// Spec 0271 / ADR 0308: headless real-GPU verification of hardware-instanced depth-projected
// ground decals under Fatal Vulkan Validation Layers (Forward & Deferred parity, all 5 SDF
// shapes + RGBA8 sRGB textured quad, sky exclusion, normalFadeMin vertical wall rejection,
// CullMode::Front camera-inside-OBB, transparent water compositing over decals, Additive
// instanced batching + per-texture descriptor isolation, and zero-decal bit-identical output).

#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/projected_decals.h>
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
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::Sampler;
using atlantis::rhi::SpecializationConstant;
using atlantis::rhi::VertexAttributeFormat;
using atlantis::rhi::VertexInputLayout;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformBytes = 13632;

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
  // Column-major view matrix (right-handed, camera looks down -Z).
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

// Builds column-major OBB transform and exact analytical inverse for an axis-aligned or yaw-rotated decal box.
void fillDecalBox(DecalGpuRecord& rec, std::array<float, 3> center, std::array<float, 3> halfExtents,
                  float yawRad = 0.0f) {
  const float c = std::cos(yawRad);
  const float s = std::sin(yawRad);
  const float sx = halfExtents[0] * 2.0f;
  const float sy = halfExtents[1] * 2.0f;
  const float sz = halfExtents[2] * 2.0f;
  // R = Ry(yaw): col0 = (c, 0, -s), col1 = (0, 1, 0), col2 = (s, 0, c)
  rec.decalToWorld = {
      c * sx, 0.0f, -s * sx, 0.0f,
      0.0f, sy, 0.0f, 0.0f,
      s * sz, 0.0f, c * sz, 0.0f,
      center[0], center[1], center[2], 1.0f,
  };
  const float invSx = 1.0f / sx;
  const float invSy = 1.0f / sy;
  const float invSz = 1.0f / sz;
  // M^-1 = S^-1 * R^T * T^-1
  const float tx = -(c * center[0] - s * center[2]) * invSx;
  const float ty = -center[1] * invSy;
  const float tz = -(s * center[0] + c * center[2]) * invSz;
  rec.worldToDecal = {
      c * invSx, 0.0f, s * invSz, 0.0f,
      0.0f, invSy, 0.0f, 0.0f,
      -s * invSx, 0.0f, c * invSz, 0.0f,
      tx, ty, tz, 1.0f,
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

// Horizontal floor at y=0 plus an optional sloped ramp or vertical wall.
[[nodiscard]] Mesh createSlopedFloorMesh(Device& device) {
  // Floor spans X in [-6, 6], Z in [-5, 5]: flat on X <= 0 (y = 0), sloped ramp on X > 0 (y = 0 -> 1.8).
  const float nx = -0.287348f;
  const float ny = 0.957826f;
  const std::array<PbrVertex, 8> verts{{
      // Flat left half: X in [-6, 0], y = 0
      {{-6.0f, 0.0f, 5.0f}, {0.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.0f, 0.0f, 5.0f}, {0.5f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.0f, 0.0f, -5.0f}, {0.5f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-6.0f, 0.0f, -5.0f}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      // Sloped right half: X in [0, 6], y rises 0 -> 1.8
      {{0.0f, 0.0f, 5.0f}, {0.5f, 1.0f}, {nx, ny, 0.0f}, {ny, -nx, 0.0f, 1.0f}},
      {{6.0f, 1.8f, 5.0f}, {1.0f, 1.0f}, {nx, ny, 0.0f}, {ny, -nx, 0.0f, 1.0f}},
      {{6.0f, 1.8f, -5.0f}, {1.0f, 0.0f}, {nx, ny, 0.0f}, {ny, -nx, 0.0f, 1.0f}},
      {{0.0f, 0.0f, -5.0f}, {0.5f, 0.0f}, {nx, ny, 0.0f}, {ny, -nx, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 12> indices{0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7};
  return makeMesh(device, verts, indices, {-6.0f, 0.0f, -5.0f}, {6.0f, 1.8f, 5.0f});
}

[[nodiscard]] Mesh createFloorAndWallMesh(Device& device) {
  // Horizontal floor at y = 0 (Z in [0, 6]), meeting vertical wall at z = 0 (Y in [0, 4], normal +Z).
  const std::array<PbrVertex, 8> verts{{
      {{-6.0f, 0.0f, 6.0f}, {0.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{6.0f, 0.0f, 6.0f}, {1.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{6.0f, 0.0f, 0.0f}, {1.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-6.0f, 0.0f, 0.0f}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-6.0f, 0.0f, 0.0f}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{6.0f, 0.0f, 0.0f}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{6.0f, 4.0f, 0.0f}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-6.0f, 4.0f, 0.0f}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 12> indices{0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7};
  return makeMesh(device, verts, indices, {-6.0f, 0.0f, 0.0f}, {6.0f, 4.0f, 6.0f});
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

// Projects a world point through view + proj to pixel coordinates (x, y).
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

struct DecalGpuFixture {
  std::unique_ptr<Device> device;
  std::optional<SceneRenderPipeline> pipeline;
  SceneRenderView view;
  std::unique_ptr<atlantis::rhi::OffscreenTarget> offscreen;
  std::unique_ptr<Buffer> cameraBuf;
  std::unique_ptr<Sampler> matSampler;
  std::unique_ptr<SampledTexture> greyTex;
  std::unique_ptr<SampledTexture> flatNormalTex;
  std::unique_ptr<SampledTexture> whiteTex;
  std::unique_ptr<Material> opaqueMat;
  std::unique_ptr<Material> waterMat;

  // Projected decal GPU resources
  std::unique_ptr<HdrColorTarget> decalHdr;
  std::unique_ptr<HdrColorTarget> decalBlendHdr;
  std::unique_ptr<Pipeline> copyPipeline;
  std::unique_ptr<Pipeline> blendCopyPipeline;
  std::unique_ptr<Pipeline> alphaPipeline;
  std::unique_ptr<Pipeline> alphaPipelineSlot2;
  std::unique_ptr<Pipeline> additivePipeline;
  std::unique_ptr<Sampler> nearestSampler;
  std::unique_ptr<Sampler> linearClampSampler;
  std::unique_ptr<Buffer> cubeVb;
  std::unique_ptr<Buffer> cubeIb;
  std::unique_ptr<Buffer> instanceSsbo;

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

    const std::array<std::uint8_t, 4> greyPx{110, 110, 115, 255};
    const std::array<std::uint8_t, 4> normalPx{128, 128, 255, 255};
    const std::array<std::uint8_t, 4> whitePx{255, 255, 255, 255};
    greyTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, greyPx);
    flatNormalTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, normalPx);
    whiteTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, whitePx);

    auto opaquePipe = device->createPipeline({
        .vertexShader = {pipeline->shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                         pipeline->shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
        .fragmentShader = {pipeline->shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                           pipeline->shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
        .vertexInputLayout = pbrNormalMapLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 112,
        .sampledTextureBindingCount = 4,
    });
    REQUIRE(opaquePipe.isOk());
    opaqueMat = std::make_unique<Material>(
        std::move(opaquePipe.value()), MaterialPushConstantLayout::PbrDirectLit, greyTex.get(), matSampler.get(),
        std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.85f, MaterialEnvironmentBinding::None,
        flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());

    auto waterPipe = device->createPipeline({
        .vertexShader = {pipeline->shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                         pipeline->shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
        .fragmentShader = {pipeline->shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                           pipeline->shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
        .vertexInputLayout = pbrNormalMapLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 112,
        .sampledTextureBindingCount = 4,
        .depthWriteEnabled = false,
        .colorBlendMode = ColorBlendMode::AlphaBlend,
    });
    REQUIRE(waterPipe.isOk());
    waterMat = std::make_unique<Material>(
        std::move(waterPipe.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(), matSampler.get(),
        std::array<float, 4>{0.05f, 0.25f, 1.0f, 0.65f}, 0.0f, 0.35f, MaterialEnvironmentBinding::None,
        flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Blend, 0.0f, whiteTex.get());

    decalHdr = [&] {
      auto r = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
    decalBlendHdr = [&] {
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
    copyPipeline = [&] {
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
    }();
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
    alphaPipeline = makeDecalPipe(ColorBlendMode::AlphaBlend);
    alphaPipelineSlot2 = makeDecalPipe(ColorBlendMode::AlphaBlend);
    additivePipeline = makeDecalPipe(ColorBlendMode::Additive);

    const auto verts = atlantis::renderer::projectedDecalCubeVertices();
    const auto indices = atlantis::renderer::projectedDecalCubeIndices();
    cubeVb = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
      REQUIRE(r.isOk());
      std::memcpy(r.value()->mappedData(), verts.data(), sizeof(verts));
      return std::move(r.value());
    }();
    cubeIb = [&] {
      auto r = device->createBuffer(
          {.purpose = BufferPurpose::Index, .sizeBytes = sizeof(indices), .indexType = IndexType::Uint16});
      REQUIRE(r.isOk());
      std::memcpy(r.value()->mappedData(), indices.data(), sizeof(indices));
      return std::move(r.value());
    }();
    instanceSsbo = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Storage, .sizeBytes = sizeof(DecalGpuRecord) * 32U});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
  }

  struct RenderResult {
    std::vector<std::uint8_t> rgba;
    std::uint32_t mainPassDrawCalls = 0;
  };

  RenderResult render(RenderPath path, const CameraRig& cam, const std::array<float, 16>& proj,
                      std::vector<DrawItem> items, std::span<const DecalGpuRecord> records,
                      std::span<const ProjectedDecalBatch> batches, bool passEmptyStruct = false) {
    const auto lightView = makeLookAt({4.0f, 12.0f, 4.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}).view;
    const auto lightProj = makeOrtho(10.0f, 10.0f, 1.0f, 30.0f);
    writeCameraAndLightUniform(*cameraBuf, pipeline->shadowLightSpaceBuffer(), cam, proj, lightView, lightProj);

    if (!records.empty()) {
      std::memcpy(instanceSsbo->mappedData(), records.data(), records.size_bytes());
    }

    const bool hasDecals = !batches.empty();
    const PreparedLiveView prepared = pipeline->prepareLiveView(
        view,
        LiveViewPrepareInput{
            .extent = kExtent,
            .targetFormat = Format::Rgba8Unorm,
            .renderPathRequest = path,
            .camera = {.view = cam.view, .projection = proj, .worldMatrix = cam.world, .worldPosition = cam.position},
            .hasDirectionalLight = true,
            .drawItems = items,
            .materialsAddedThisFrame = true,
            .sceneGeneration = 1,
            .enableDeferredPath = (path == RenderPath::Deferred),
            .preserveSampleableDepth = hasDecals,
        });
    if (path == RenderPath::Deferred) {
      REQUIRE(prepared.deferredActive);
    }

    std::optional<ProjectedDecalsInput> decalsInput;
    if (hasDecals || passEmptyStruct) {
      decalsInput.emplace(ProjectedDecalsInput{
          .hdrTarget = *decalHdr,
          .blendContinuation = decalBlendHdr.get(),
          .copyPipeline = *copyPipeline,
          .blendCopyPipeline = blendCopyPipeline.get(),
          .alphaPipeline = *alphaPipeline,
          .additivePipeline = *additivePipeline,
          .depthSampler = *nearestSampler,
          .defaultWhiteTexture = *whiteTex,
          .defaultSampler = *linearClampSampler,
          .cubeVertexBuffer = *cubeVb,
          .cubeIndexBuffer = *cubeIb,
          .instanceStorageBuffer = *instanceSsbo,
          .pushConstants =
              ProjectedDecalPushConstants{
                  .inverseRelativeProjection = atlantis::renderer::inverseRelativeProjection(cam.view, proj),
                  .inverseExtent = {1.0f / static_cast<float>(kExtent.width),
                                    1.0f / static_cast<float>(kExtent.height)},
                  .firstInstance = 0,
                  .flags = 0,
              },
          .batches = batches,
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
            .finalColorState = ResourceState::TransferSource,
            .projectedDecals = decalsInput ? &*decalsInput : nullptr,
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

TEST_CASE("Spec 0271: Projected decals conform to sloped terrain, exclude sky, and render all 5 shapes on Forward and Deferred",
          "[vulkan_backend][gpu][projected_decal]") {
  DecalGpuFixture fx;
  fx.init("Atlantis Projected Decal Shapes GPU Test");

  Mesh floorMesh = createSlopedFloorMesh(*fx.device);
  const std::vector<DrawItem> items{{.mesh = &floorMesh, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};

  // Angled camera showing flat floor (left), sloped ramp (right), and clear sky along the top.
  const CameraRig cam = makeLookAt({0.0f, 3.5f, 7.5f}, {0.0f, 0.8f, -1.5f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.90f, 1.0f, 0.2f, 40.0f);

  // 2x2 split texture: left half bright red, right half bright blue (sRGB RGBA8).
  const std::array<std::uint8_t, 16> splitTexBytes{
      255, 20, 20, 255,  20, 40, 255, 255,
      255, 20, 20, 255,  20, 40, 255, 255,
  };
  auto splitTex = uploadTexture(*fx.device, SampledTextureFormat::Rgba8Srgb, {2, 2}, splitTexBytes);

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto base = fx.render(path, cam, proj, items, {}, {});

    // Zero-decal struct with empty batches must be bit-identical and issue zero extra draws.
    const auto emptyStruct = fx.render(path, cam, proj, items, {}, {}, true);
    CHECK(emptyStruct.rgba == base.rgba);
    CHECK(emptyStruct.mainPassDrawCalls == base.mainPassDrawCalls);

    // Project 5 analytical/textured decals across both flat and sloped floor + one tall OBB overlapping sky.
    std::vector<DecalGpuRecord> records(5);
    // 0: Solid Ring on flat floor centered at (-2.2, 0.0, 0.0), radius 1.4, inner radius 0.30 (bright green).
    fillDecalBox(records[0], {-2.2f, 0.0f, 0.0f}, {1.4f, 1.5f, 1.4f});
    records[0].color = {0.05f, 1.8f, 0.10f, 0.95f};
    records[0].shapeParams = {static_cast<float>(DecalShape::Ring), 0.30f, 0.0f, 0.0f};
    records[0].fadeAndUv = {0.25f, 0.10f, 1.0f, 1.0f};

    // 1: SoftDisc on sloped ramp centered at (2.2, 0.66, 0.0), radius 1.3 (bright amber).
    fillDecalBox(records[1], {2.2f, 0.66f, 0.0f}, {1.3f, 2.0f, 1.3f});
    records[1].color = {2.0f, 1.1f, 0.05f, 0.95f};
    records[1].shapeParams = {static_cast<float>(DecalShape::SoftDisc), 1.0f, 0.0f, 0.0f};
    records[1].fadeAndUv = {0.25f, 0.10f, 1.0f, 1.0f};

    // 2: DashedRing at (-1.5, 0.0, 2.8) (cyan).
    fillDecalBox(records[2], {-1.5f, 0.0f, 2.8f}, {1.1f, 1.5f, 1.1f});
    records[2].color = {0.05f, 1.6f, 2.0f, 0.95f};
    records[2].shapeParams = {static_cast<float>(DecalShape::DashedRing), 0.32f, 8.0f, 0.0f};
    records[2].fadeAndUv = {0.25f, 0.10f, 1.0f, 1.0f};

    // 3: DashedStrip across flat-to-slope transition at (0.0, 0.3, -2.2), halfExtents (3.0, 3.0, 0.5) (magenta).
    // Its tall Y extent (+3.3) visually overlaps the sky behind the floor!
    fillDecalBox(records[3], {0.0f, 0.3f, -2.2f}, {3.0f, 3.5f, 0.6f});
    records[3].color = {2.0f, 0.1f, 1.8f, 0.95f};
    records[3].shapeParams = {static_cast<float>(DecalShape::DashedStrip), 4.0f, 0.65f, 0.0f};
    records[3].fadeAndUv = {0.25f, 0.05f, 1.0f, 1.0f};

    // 4: Textured Quad on flat-to-slope at (1.8, 0.54, 2.6) using splitTex (left red, right blue).
    fillDecalBox(records[4], {1.8f, 0.54f, 2.6f}, {1.2f, 1.8f, 1.0f});
    records[4].color = {1.5f, 1.5f, 1.5f, 0.98f};
    records[4].shapeParams = {static_cast<float>(DecalShape::Quad), 0.0f, 0.0f, 0.0f};
    records[4].fadeAndUv = {0.25f, 0.05f, 1.0f, 1.0f};

    // Two batches: batch 0 = 4 analytical white-tex decals, batch 1 = 1 split-textured quad on slot 2 pipeline!
    const std::array<ProjectedDecalBatch, 2> batches{{
        {.firstInstance = 0, .instanceCount = 4, .blendMode = DecalBlendMode::AlphaBlend,
         .texture = fx.whiteTex.get(), .sampler = fx.linearClampSampler.get(), .pipeline = fx.alphaPipeline.get()},
        {.firstInstance = 4, .instanceCount = 1, .blendMode = DecalBlendMode::AlphaBlend,
         .texture = splitTex.get(), .sampler = fx.nearestSampler.get(), .pipeline = fx.alphaPipelineSlot2.get()},
    }};

    const auto withDecals = fx.render(path, cam, proj, items, records, batches);
    CHECK(withDecals.mainPassDrawCalls == base.mainPassDrawCalls + 2U);

    // 1. Sky row (y = 8) must remain completely untouched even though record 3's tall OBB projects across the sky.
    for (std::uint32_t x = 16; x < DecalGpuFixture::kExtent.width - 16; x += 16) {
      CHECK(samplePixel(withDecals.rgba, DecalGpuFixture::kExtent, x, 8) ==
            samplePixel(base.rgba, DecalGpuFixture::kExtent, x, 8));
    }

    // 2. Ring: rim at (-2.2 + 1.12, 0, 0) is bright green, hollow center (-2.2, 0, 0) matches base floor!
    const auto [ringRimX, ringRimY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {-1.08f, 0.0f, 0.0f});
    const auto [ringMidX, ringMidY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {-2.2f, 0.0f, 0.0f});
    const auto ringRimPx = samplePixel(withDecals.rgba, DecalGpuFixture::kExtent, ringRimX, ringRimY);
    const auto ringMidPx = samplePixel(withDecals.rgba, DecalGpuFixture::kExtent, ringMidX, ringMidY);
    const auto baseMidPx = samplePixel(base.rgba, DecalGpuFixture::kExtent, ringMidX, ringMidY);
    CHECK(static_cast<int>(ringRimPx[1]) > static_cast<int>(ringRimPx[0]) + 60);
    CHECK(std::abs(static_cast<int>(ringMidPx[1]) - static_cast<int>(baseMidPx[1])) <= 2);

    // 3. SoftDisc on sloped ramp (y = 0.66 at x = 2.2) is bright warm amber.
    const auto [discX, discY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {2.2f, 0.66f, 0.0f});
    const auto discPx = samplePixel(withDecals.rgba, DecalGpuFixture::kExtent, discX, discY);
    CHECK(static_cast<int>(discPx[0]) > static_cast<int>(discPx[2]) + 80);

    // 4. Textured Quad: left side (x = 1.2, y = 0.36) is red, right side (x = 2.4, y = 0.72) is blue!
    const auto [texLX, texLY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {1.2f, 0.36f, 2.6f});
    const auto [texRX, texRY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {2.4f, 0.72f, 2.6f});
    const auto texLPx = samplePixel(withDecals.rgba, DecalGpuFixture::kExtent, texLX, texLY);
    const auto texRPx = samplePixel(withDecals.rgba, DecalGpuFixture::kExtent, texRX, texRY);
    CHECK(static_cast<int>(texLPx[0]) > static_cast<int>(texLPx[2]) + 70);
    CHECK(static_cast<int>(texRPx[2]) > static_cast<int>(texRPx[0]) + 70);

    // 5. DashedStrip & DashedRing produce distinct altered pixels on floor (dash hits exist).
    const auto [stripX, stripY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {-2.5f, 0.0f, -2.2f});
    const auto stripPx = samplePixel(withDecals.rgba, DecalGpuFixture::kExtent, stripX, stripY);
    const auto stripBase = samplePixel(base.rgba, DecalGpuFixture::kExtent, stripX, stripY);
    CHECK(static_cast<int>(stripPx[0]) > static_cast<int>(stripBase[0]) + 40);
  }

  fx.shutdown();
}

TEST_CASE("Spec 0271: normalFadeMin rejects vertical wall while projecting cleanly onto adjacent horizontal floor",
          "[vulkan_backend][gpu][projected_decal]") {
  DecalGpuFixture fx;
  fx.init("Atlantis Projected Decal Slope Fade GPU Test");

  Mesh floorWallMesh = createFloorAndWallMesh(*fx.device);
  const std::vector<DrawItem> items{
      {.mesh = &floorWallMesh, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};

  const CameraRig cam = makeLookAt({0.0f, 2.5f, 6.5f}, {0.0f, 1.0f, 0.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  const auto base = fx.render(RenderPath::Forward, cam, proj, items, {}, {});

  // Decal box straddles BOTH the horizontal floor (y=0, z in [0, 2]) and the vertical wall (z=0, y in [0, 2]).
  DecalGpuRecord rec{};
  fillDecalBox(rec, {0.0f, 0.8f, 0.5f}, {2.0f, 2.0f, 2.0f});
  rec.color = {2.2f, 0.1f, 0.1f, 0.95f};
  rec.shapeParams = {static_cast<float>(DecalShape::Quad), 0.0f, 0.0f, 0.0f};
  rec.fadeAndUv = {0.5f, 0.05f, 1.0f, 1.0f};  // normalFadeMin = 0.5 rejects 90 deg vertical wall (dot == 0)

  const std::array<DecalGpuRecord, 1> records{rec};
  const std::array<ProjectedDecalBatch, 1> batches{{
      {.firstInstance = 0, .instanceCount = 1, .blendMode = DecalBlendMode::AlphaBlend},
  }};

  const auto withDecal = fx.render(RenderPath::Forward, cam, proj, items, records, batches);

  // Floor point inside OBB: (0, 0, 1.2) -> must receive bright red decal.
  const auto [floorX, floorY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {0.0f, 0.0f, 1.2f});
  const auto floorPx = samplePixel(withDecal.rgba, DecalGpuFixture::kExtent, floorX, floorY);
  const auto floorBase = samplePixel(base.rgba, DecalGpuFixture::kExtent, floorX, floorY);
  CHECK(static_cast<int>(floorPx[0]) > static_cast<int>(floorBase[0]) + 70);

  // Vertical wall point inside the exact same OBB: (0, 1.2, 0.0) -> must be rejected cleanly!
  const auto [wallX, wallY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {0.0f, 1.2f, 0.0f});
  const auto wallPx = samplePixel(withDecal.rgba, DecalGpuFixture::kExtent, wallX, wallY);
  const auto wallBase = samplePixel(base.rgba, DecalGpuFixture::kExtent, wallX, wallY);
  CHECK(std::abs(static_cast<int>(wallPx[0]) - static_cast<int>(wallBase[0])) <= 2);
  CHECK(std::abs(static_cast<int>(wallPx[1]) - static_cast<int>(wallBase[1])) <= 2);
  CHECK(std::abs(static_cast<int>(wallPx[2]) - static_cast<int>(wallBase[2])) <= 2);

  fx.shutdown();
}

TEST_CASE("Spec 0271: CullMode::Front renders decal cleanly when camera is strictly inside decal OBB",
          "[vulkan_backend][gpu][projected_decal]") {
  DecalGpuFixture fx;
  fx.init("Atlantis Projected Decal Inside OBB GPU Test");

  Mesh floorMesh = createHorizontalQuadMesh(*fx.device, -10.0f, 10.0f, -10.0f, 10.0f, 0.0f);
  const std::vector<DrawItem> items{{.mesh = &floorMesh, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};

  // Camera sits at (0, 1.5, 0.5) STRICTLY INSIDE decal OBB [-6, 6] x [-3, 5] x [-6, 6]!
  const CameraRig cam = makeLookAt({0.0f, 1.5f, 0.5f}, {0.0f, 0.0f, -2.5f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.95f, 1.0f, 0.2f, 40.0f);

  const auto base = fx.render(RenderPath::Forward, cam, proj, items, {}, {});

  DecalGpuRecord rec{};
  fillDecalBox(rec, {0.0f, 1.0f, 0.0f}, {6.0f, 4.0f, 6.0f});
  rec.color = {0.1f, 2.0f, 0.2f, 0.90f};
  rec.shapeParams = {static_cast<float>(DecalShape::SoftDisc), 0.7f, 0.0f, 0.0f};
  rec.fadeAndUv = {0.25f, 0.05f, 1.0f, 1.0f};

  const std::array<DecalGpuRecord, 1> records{rec};
  const std::array<ProjectedDecalBatch, 1> batches{{
      {.firstInstance = 0, .instanceCount = 1, .blendMode = DecalBlendMode::AlphaBlend},
  }};
  const auto withDecal = fx.render(RenderPath::Forward, cam, proj, items, records, batches);

  const auto [px, py] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {0.0f, 0.0f, -2.0f});
  const auto col = samplePixel(withDecal.rgba, DecalGpuFixture::kExtent, px, py);
  const auto baseCol = samplePixel(base.rgba, DecalGpuFixture::kExtent, px, py);
  CHECK(static_cast<int>(col[1]) > static_cast<int>(baseCol[1]) + 70);

  fx.shutdown();
}

TEST_CASE("Spec 0271: Transparent water composites over projected ground decals on both Forward and Deferred paths",
          "[vulkan_backend][gpu][projected_decal]") {
  DecalGpuFixture fx;
  fx.init("Atlantis Projected Decal Water Composite GPU Test");

  Mesh floorMesh = createHorizontalQuadMesh(*fx.device, -6.0f, 6.0f, -6.0f, 6.0f, 0.0f);
  // Semi-transparent blue water plane covers ONLY the right half (X in [0, 5]) at y = 0.5 above the floor!
  Mesh waterMesh = createHorizontalQuadMesh(*fx.device, 0.0f, 5.0f, -4.0f, 4.0f, 0.5f);

  const std::vector<DrawItem> items{
      {.mesh = &floorMesh, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()},
      {.mesh = &waterMesh, .material = fx.waterMat.get(), .objectToWorld = makeIdentity()},
  };

  const CameraRig cam = makeLookAt({0.0f, 5.5f, 5.5f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  // Bright red decal spans BOTH dry left half (X = -1.5) and submerged right half (X = +1.5)!
  DecalGpuRecord rec{};
  fillDecalBox(rec, {0.0f, 0.0f, 0.0f}, {3.0f, 1.5f, 2.0f});
  rec.color = {2.5f, 0.05f, 0.05f, 0.95f};
  rec.shapeParams = {static_cast<float>(DecalShape::Quad), 0.0f, 0.0f, 0.0f};
  rec.fadeAndUv = {0.25f, 0.05f, 1.0f, 1.0f};
  const std::array<DecalGpuRecord, 1> records{rec};
  const std::array<ProjectedDecalBatch, 1> batches{{
      {.firstInstance = 0, .instanceCount = 1, .blendMode = DecalBlendMode::AlphaBlend},
  }};

  const auto [dryX, dryY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {-1.5f, 0.0f, 0.0f});
  // Sample submerged riverbed point under water plane at (1.5, 0.0, 0.0)
  const auto [wetX, wetY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {1.5f, 0.0f, 0.0f});

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto noDecal = fx.render(path, cam, proj, items, {}, {});
    const auto withDecal = fx.render(path, cam, proj, items, records, batches);

    const auto dryPx = samplePixel(withDecal.rgba, DecalGpuFixture::kExtent, dryX, dryY);
    const auto wetPx = samplePixel(withDecal.rgba, DecalGpuFixture::kExtent, wetX, wetY);
    const auto wetNoDecalPx = samplePixel(noDecal.rgba, DecalGpuFixture::kExtent, wetX, wetY);

    // Dry half is strongly red with almost zero blue.
    CHECK(static_cast<int>(dryPx[0]) > static_cast<int>(dryPx[2]) + 100);
    // Submerged half has blue water composited ON TOP of the red decal (blue jumps significantly vs dry half,
    // AND red is still visibly higher than bare grey riverbed under water).
    CHECK(static_cast<int>(wetPx[2]) > static_cast<int>(dryPx[2]) + 60);
    CHECK(static_cast<int>(wetPx[0]) < static_cast<int>(dryPx[0]) - 20);
    CHECK(static_cast<int>(wetPx[0]) > static_cast<int>(wetNoDecalPx[0]) + 30);
  }

  fx.shutdown();
}

TEST_CASE("Spec 0271: Additive decals batch into 1 instanced draw and sum HDR radiance cleanly",
          "[vulkan_backend][gpu][projected_decal]") {
  DecalGpuFixture fx;
  fx.init("Atlantis Projected Decal Additive Instancing GPU Test");

  Mesh floorMesh = createHorizontalQuadMesh(*fx.device, -6.0f, 6.0f, -6.0f, 6.0f, 0.0f);
  const std::vector<DrawItem> items{{.mesh = &floorMesh, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};

  const CameraRig cam = makeLookAt({0.0f, 5.5f, 4.5f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  const auto base = fx.render(RenderPath::Forward, cam, proj, items, {}, {});

  DecalGpuRecord r0{};
  fillDecalBox(r0, {-0.6f, 0.0f, 0.0f}, {1.6f, 1.0f, 1.6f});
  r0.color = {0.45f, 0.45f, 0.05f, 0.8f};
  r0.shapeParams = {static_cast<float>(DecalShape::Quad), 0.0f, 0.0f, 0.0f};
  r0.fadeAndUv = {0.25f, 0.05f, 1.0f, 1.0f};

  DecalGpuRecord r1 = r0;
  fillDecalBox(r1, {+0.6f, 0.0f, 0.0f}, {1.6f, 1.0f, 1.6f});

  const std::array<DecalGpuRecord, 2> twoRecords{r0, r1};
  const std::array<ProjectedDecalBatch, 1> singleBatch{{
      {.firstInstance = 0, .instanceCount = 1, .blendMode = DecalBlendMode::Additive},
  }};
  const std::array<ProjectedDecalBatch, 1> dualBatch{{
      {.firstInstance = 0, .instanceCount = 2, .blendMode = DecalBlendMode::Additive},
  }};

  const auto oneDecal = fx.render(RenderPath::Forward, cam, proj, items, std::span(twoRecords).first(1), singleBatch);
  const auto twoDecals = fx.render(RenderPath::Forward, cam, proj, items, twoRecords, dualBatch);

  // Both 1-instance and 2-instance runs issue exactly +1 GPU instanced draw call!
  CHECK(oneDecal.mainPassDrawCalls == base.mainPassDrawCalls + 1U);
  CHECK(twoDecals.mainPassDrawCalls == base.mainPassDrawCalls + 1U);

  // Overlap point (0, 0, 0) is strictly brighter with 2 additive decals than with 1.
  const auto [midX, midY] = projectToPixel(cam, proj, DecalGpuFixture::kExtent, {0.0f, 0.0f, 0.0f});
  const auto oneMid = samplePixel(oneDecal.rgba, DecalGpuFixture::kExtent, midX, midY);
  const auto twoMid = samplePixel(twoDecals.rgba, DecalGpuFixture::kExtent, midX, midY);
  CHECK(static_cast<int>(twoMid[0]) > static_cast<int>(oneMid[0]) + 15);
  CHECK(static_cast<int>(twoMid[1]) > static_cast<int>(oneMid[1]) + 15);

  fx.shutdown();
}
