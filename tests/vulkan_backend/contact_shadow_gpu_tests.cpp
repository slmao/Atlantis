// Spec 0315 / ADR 0349: headless real-GPU verification of DeferredResolve inline
// directional screen-space contact shadows under Fatal Vulkan Validation Layers.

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
using atlantis::renderer::ViewContactShadowSettings;
using atlantis::renderer::ViewEffectsSettings;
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
using atlantis::rhi::SampledTextureFormat;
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

[[nodiscard]] Mesh createGroundQuad(Device& device, float halfSize) {
  const std::array<PbrVertex, 4> verts{{
      {{-halfSize, 0.0f, halfSize}, {0.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{halfSize, 0.0f, halfSize}, {1.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{halfSize, 0.0f, -halfSize}, {1.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-halfSize, 0.0f, -halfSize}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  return makeMesh(device, verts, indices, {-halfSize, -0.05f, -halfSize}, {halfSize, 0.05f, halfSize});
}

[[nodiscard]] Mesh createBoxMesh(Device& device, float hx, float height, float hz) {
  std::vector<PbrVertex> v;
  std::vector<std::uint16_t> idx;
  const auto addQuad = [&](std::array<float, 3> p0, std::array<float, 3> p1, std::array<float, 3> p2,
                           std::array<float, 3> p3, std::array<float, 3> n, std::array<float, 4> t) {
    const auto base = static_cast<std::uint16_t>(v.size());
    v.push_back({{p0[0], p0[1], p0[2]}, {0, 1}, {n[0], n[1], n[2]}, {t[0], t[1], t[2], t[3]}});
    v.push_back({{p1[0], p1[1], p1[2]}, {1, 1}, {n[0], n[1], n[2]}, {t[0], t[1], t[2], t[3]}});
    v.push_back({{p2[0], p2[1], p2[2]}, {1, 0}, {n[0], n[1], n[2]}, {t[0], t[1], t[2], t[3]}});
    v.push_back({{p3[0], p3[1], p3[2]}, {0, 0}, {n[0], n[1], n[2]}, {t[0], t[1], t[2], t[3]}});
    idx.insert(idx.end(), {base, static_cast<std::uint16_t>(base + 1), static_cast<std::uint16_t>(base + 2),
                           base, static_cast<std::uint16_t>(base + 2), static_cast<std::uint16_t>(base + 3)});
  };
  // +Z front, -Z back, +X right, -X left, +Y top
  addQuad({-hx, 0, hz}, {hx, 0, hz}, {hx, height, hz}, {-hx, height, hz}, {0, 0, 1}, {1, 0, 0, 1});
  addQuad({hx, 0, -hz}, {-hx, 0, -hz}, {-hx, height, -hz}, {hx, height, -hz}, {0, 0, -1}, {-1, 0, 0, 1});
  addQuad({hx, 0, hz}, {hx, 0, -hz}, {hx, height, -hz}, {hx, height, hz}, {1, 0, 0}, {0, 0, -1, 1});
  addQuad({-hx, 0, -hz}, {-hx, 0, hz}, {-hx, height, hz}, {-hx, height, -hz}, {-1, 0, 0}, {0, 0, 1, 1});
  addQuad({-hx, height, hz}, {hx, height, hz}, {hx, height, -hz}, {-hx, height, -hz}, {0, 1, 0}, {1, 0, 0, 1});
  return makeMesh(device, v, idx, {-hx, 0.0f, -hz}, {hx, height, hz});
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
  // Sun shines from +X/+Y toward -X/-Y (direction from sun = (-0.75, -0.66, 0.0)).
  const std::array<float, 8> dirLight{-0.75f, -0.6614f, 0.0f, 0.0f, 1.0f, 0.98f, 0.95f, 3.2f};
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

TEST_CASE("Spec 0315: DeferredResolve contact shadows darken prop contact wake without open-ground self-shadowing",
          "[vulkan_backend][gpu][contact_shadow][spec0315]") {
  constexpr Extent2D kExtent{256, 256};

  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Contact Shadow GPU Test", .enableValidationLayers = true});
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
  auto matSampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
  REQUIRE(matSampler.isOk());

  const std::array<std::uint8_t, 4> groundPx{210, 200, 185, 255};
  const std::array<std::uint8_t, 4> normalPx{128, 128, 255, 255};
  const std::array<std::uint8_t, 4> whitePx{255, 255, 255, 255};
  auto groundTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, groundPx);
  auto flatNormalTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, normalPx);
  auto whiteTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, whitePx);

  auto p = device->createPipeline({
      .vertexShader = {pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                       pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
      .fragmentShader = {pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                         pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
      .vertexInputLayout = pbrLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = 128,
      .sampledTextureBindingCount = 4,
  });
  REQUIRE(p.isOk());
  auto mat = std::make_unique<Material>(
      std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, groundTex.get(), matSampler.value().get(),
      std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.90f, MaterialEnvironmentBinding::None,
      flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
      std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());

  Mesh groundMesh = createGroundQuad(*device, 10.0f);
  Mesh blockMesh = createBoxMesh(*device, 0.40f, 0.90f, 0.40f);
  std::vector<DrawItem> items{
      {.mesh = &groundMesh, .material = mat.get(), .objectToWorld = makeIdentity()},
      {.mesh = &blockMesh, .material = mat.get(), .objectToWorld = makeIdentity()},
  };
  // Omit block from shadowCasterDrawItems to isolate screen-space contact shadow grounding across CSM bias gaps.
  std::vector<DrawItem> groundOnlyShadowCasters{
      {.mesh = &groundMesh, .material = mat.get(), .objectToWorld = makeIdentity()},
  };

  const CameraRig cam = makeLookAt({0.0f, 5.0f, 7.5f}, {0.0f, 0.2f, 0.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 50.0f);
  const auto lightView = makeLookAt({7.5f, 6.6f, 0.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}).view;
  const auto lightProj = makeOrtho(12.0f, 12.0f, 1.0f, 35.0f);
  writeCameraAndLightUniform(*cameraBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, proj, lightView, lightProj);

  const auto renderFrame = [&](ViewContactShadowSettings contactSettings) {
    ViewEffectsSettings effects{};
    effects.contactShadows = contactSettings;
    const PreparedLiveView prepared = pipeline.prepareLiveView(
        view,
        LiveViewPrepareInput{
            .extent = kExtent,
            .targetFormat = Format::Rgba8Unorm,
            .renderPathRequest = RenderPath::Deferred,
            .camera = {.view = cam.view, .projection = proj, .worldMatrix = cam.world, .worldPosition = cam.position},
            .effects = effects,
            .hasDirectionalLight = true,
            .drawItems = items,
            .materialsAddedThisFrame = true,
            .sceneGeneration = 1,
            .enableDeferredPath = true,
        });
    REQUIRE(prepared.deferredActive);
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
            .shadowCasterDrawItems = groundOnlyShadowCasters,
            .finalColorState = ResourceState::TransferSource,
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    return readbackTarget(*device, *target.value(), kExtent);
  };

  const auto baseline = renderFrame(ViewContactShadowSettings{0.0f, 1.4f, 0.45f, 0.015f});
  const auto contactOn = renderFrame(ViewContactShadowSettings{1.0f, 1.4f, 0.45f, 0.015f});
  const auto baselineAgain = renderFrame(ViewContactShadowSettings{0.0f, 1.4f, 0.45f, 0.015f});

  // Disabled contact shadows remain strictly bit-identical.
  CHECK(baseline == baselineAgain);

  // Ground pixel directly in the -X sun-shadow contact wake behind the block (-0.65, 0.0, 0.0) darkens significantly.
  const auto [wakeX, wakeY] = projectToPixel(cam, proj, kExtent, {-0.65f, 0.0f, 0.0f});
  const auto baseWake = samplePixel(baseline, kExtent, wakeX, wakeY);
  const auto csWake = samplePixel(contactOn, kExtent, wakeX, wakeY);
  CHECK(static_cast<int>(csWake[0]) + 45 < static_cast<int>(baseWake[0]));
  CHECK(static_cast<int>(csWake[1]) + 45 < static_cast<int>(baseWake[1]));

  // Open sunlit ground far from the block (+3.2, 0.0, 0.0) and (-3.2, 0.0, 0.0) has zero self-shadowing.
  const auto [openRX, openRY] = projectToPixel(cam, proj, kExtent, {3.2f, 0.0f, 0.0f});
  const auto [openLX, openLY] = projectToPixel(cam, proj, kExtent, {-3.2f, 0.0f, 0.0f});
  const auto baseOpenR = samplePixel(baseline, kExtent, openRX, openRY);
  const auto csOpenR = samplePixel(contactOn, kExtent, openRX, openRY);
  const auto baseOpenL = samplePixel(baseline, kExtent, openLX, openLY);
  const auto csOpenL = samplePixel(contactOn, kExtent, openLX, openLY);
  CHECK(std::abs(static_cast<int>(csOpenR[0]) - static_cast<int>(baseOpenR[0])) <= 2);
  CHECK(std::abs(static_cast<int>(csOpenL[0]) - static_cast<int>(baseOpenL[0])) <= 2);

  view.retire();
  pipeline.shutdown();
  REQUIRE(device->waitIdle().isOk());
}
