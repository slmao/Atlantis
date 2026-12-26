// Spec 0292 R3 / ADR 0329 D3: Dedicated VFX GPU regression test suite in atlantis_image_regression_gpu_tests.
// Exercises the full VfxHost -> VfxEvaluator -> SceneRenderPipeline -> Renderer (RenderGraph) -> OffscreenTarget
// path across both Forward and Deferred under Fatal Vulkan Validation Layers (VVL = 0):
//   1. CPU VFX stack (Impact_Metal sprites + soft fade + 3D Debris_Shatter meshes + Ribbon_Trail + local point light),
//      exact two-frame repeatability (maxChannelDiff == 0), Forward/Deferred visual parity, and atomic live .avfx hot-reload.
//   2. GPU Compute alive-list compaction + vkCmdDrawIndexedIndirect (Spec 0292 R2) across Forward & Deferred,
//      replay consistency, and visual parity.

#include "support/pixel_diff.h"

#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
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
#include <atlantis/runtime/vfx_host.h>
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

using namespace atlantis::asset_system;
using namespace atlantis::image_regression;
using namespace atlantis::renderer;
using namespace atlantis::rhi;
using namespace atlantis::runtime;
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
  return {
      .view = {s[0], u[0], -f[0], 0.0f, s[1], u[1], -f[1], 0.0f, s[2], u[2], -f[2], 0.0f,
               -dot(s, eye), -dot(u, eye), dot(f, eye), 1.0f},
      .world = {s[0], s[1], s[2], 0.0f, u[0], u[1], u[2], 0.0f, -f[0], -f[1], -f[2], 0.0f,
                eye[0], eye[1], eye[2], 1.0f},
      .position = eye,
  };
}

[[nodiscard]] Mesh createBackdropQuad(Device& device, float halfW, float halfH, float z) {
  const std::array<PbrVertex, 4> verts{{
      {{-halfW, -halfH, z}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{halfW, -halfH, z}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{halfW, halfH, z}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-halfW, halfH, z}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
  REQUIRE(vb.isOk());
  std::memcpy(vb.value()->mappedData(), verts.data(), sizeof(verts));
  auto ib = device.createBuffer(
      {.purpose = BufferPurpose::Index, .sizeBytes = sizeof(indices), .indexType = IndexType::Uint16});
  REQUIRE(ib.isOk());
  std::memcpy(ib.value()->mappedData(), indices.data(), sizeof(indices));
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6U, {0.0f, 0.0f, z},
              MeshLocalBounds{{-halfW, -halfH, z}, {halfW, halfH, z}});
}

[[nodiscard]] Mesh createHorizontalFloorQuad(Device& device, float halfW, float zMin, float zMax, float y) {
  const std::array<PbrVertex, 4> verts{{
      {{-halfW, y, zMax}, {0.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{halfW, y, zMax}, {1.0f, 1.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{halfW, y, zMin}, {1.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-halfW, y, zMin}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
  REQUIRE(vb.isOk());
  std::memcpy(vb.value()->mappedData(), verts.data(), sizeof(verts));
  auto ib = device.createBuffer(
      {.purpose = BufferPurpose::Index, .sizeBytes = sizeof(indices), .indexType = IndexType::Uint16});
  REQUIRE(ib.isOk());
  std::memcpy(ib.value()->mappedData(), indices.data(), sizeof(indices));
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6U, {0.0f, y, 0.5f * (zMin + zMax)},
              MeshLocalBounds{{-halfW, y - 0.01f, zMin}, {halfW, y + 0.01f, zMax}});
}

[[nodiscard]] Mesh createVerticalQuad(Device& device, float minX, float maxX, float minY, float maxY, float z) {
  const std::array<PbrVertex, 4> verts{{
      {{minX, minY, z}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{maxX, minY, z}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{maxX, maxY, z}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{minX, maxY, z}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
  REQUIRE(vb.isOk());
  std::memcpy(vb.value()->mappedData(), verts.data(), sizeof(verts));
  auto ib = device.createBuffer(
      {.purpose = BufferPurpose::Index, .sizeBytes = sizeof(indices), .indexType = IndexType::Uint16});
  REQUIRE(ib.isOk());
  std::memcpy(ib.value()->mappedData(), indices.data(), sizeof(indices));
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6U, {0.5f * (minX + maxX), 0.5f * (minY + maxY), z},
              MeshLocalBounds{{minX, minY, z - 0.01f}, {maxX, maxY, z + 0.01f}});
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
  const auto res = builder.declareResource("vfx_reg_tex");
  const auto pass = builder.declarePass("vfx_reg_upload");
  builder.writes(pass, res, ResourceState::TransferDestination);
  builder.setExecute(pass, [&](CommandList& c) { c.copyBufferToTexture(*staging.value(), *tex.value()); });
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

void writeCameraUniform(Buffer& cameraBuf, Buffer& shadowLightBuf, const CameraRig& cam,
                        const std::array<float, 16>& proj, const std::array<float, 16>& lightView,
                        const std::array<float, 16>& lightProj) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  std::memcpy(dst + 0, cam.view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  const std::uint32_t dirCount = 1U;
  const std::uint32_t ptCount = 1U;
  std::memcpy(dst + 128, &dirCount, 4);
  std::memcpy(dst + 132, &ptCount, 4);
  const std::array<float, 8> dirLight{0.25f, -0.90f, -0.35f, 0.0f, 1.0f, 0.96f, 0.90f, 1.5f};
  std::memcpy(dst + 144, dirLight.data(), sizeof(dirLight));
  // Local warm point light near origin so lit VFX sprites/meshes/ribbons pick up local illumination.
  const std::array<float, 8> ptLight{0.0f, 0.8f, 1.5f, 8.0f, 1.4f, 0.95f, 0.55f, 4.5f};
  std::memcpy(dst + 176, ptLight.data(), sizeof(ptLight));
  std::memcpy(dst + 2224, cam.position.data(), sizeof(cam.position));
  const std::array<float, 4> sh0{0.04f, 0.04f, 0.06f, 0.0f};
  std::memcpy(dst + 2240, sh0.data(), sizeof(sh0));
  std::memcpy(dst + 2384, lightView.data(), 64);
  std::memcpy(dst + 2448, lightProj.data(), 64);

  auto* lightDst = static_cast<std::uint8_t*>(shadowLightBuf.mappedData());
  std::memcpy(lightDst + 0, lightView.data(), 64);
  std::memcpy(lightDst + 64, lightProj.data(), 64);
}

[[nodiscard]] PixelBuffer readbackPixelBuffer(Device& device, RenderTarget& target, Extent2D extent) {
  const std::size_t bytes = static_cast<std::size_t>(extent.width) * extent.height * 4U;
  auto readback = device.createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = bytes});
  REQUIRE(readback.isOk());
  auto cmd = device.createCommandList();
  REQUIRE(cmd.isOk());
  atlantis::render_graph::RenderGraphBuilder builder;
  const auto res = builder.declareResource("vfx_reg_color");
  const auto pass = builder.declarePass("vfx_reg_copy");
  builder.writes(pass, res, ResourceState::TransferSource);
  builder.setExecute(pass, [&](CommandList& c) { c.copyRenderTargetToBuffer(target, *readback.value()); });
  const auto compiled = builder.compile();
  REQUIRE(compiled.isOk());
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .target = &target,
                                    .incomingState = ResourceState::TransferSource}},
                                  *cmd.value());
  REQUIRE(device.submit(std::move(cmd.value()), target).isOk());
  REQUIRE(device.waitIdle().isOk());

  PixelBuffer out;
  out.width = extent.width;
  out.height = extent.height;
  out.rgba8.resize(bytes);
  std::memcpy(out.rgba8.data(), readback.value()->mappedData(), bytes);
  return out;
}

void configureVfxHostShaders(VfxHost& host, const ShaderManifest& manifest) {
  const auto vfxVs = manifest.resolveVertexSpirv("vfx_particle");
  const auto vfxFs = manifest.resolveFragmentSpirv("vfx_particle");
  REQUIRE(vfxVs.has_value());
  REQUIRE(vfxFs.has_value());
  host.setShaderPaths(vfxVs->string(), vfxFs->string());

  const auto softVs = manifest.resolveVertexSpirv("vfx_particle_soft");
  const auto softFs = manifest.resolveFragmentSpirv("vfx_particle_soft");
  const auto ribVs = manifest.resolveVertexSpirv("vfx_ribbon");
  const auto ribFs = manifest.resolveFragmentSpirv("vfx_ribbon");
  const auto ribSoftVs = manifest.resolveVertexSpirv("vfx_ribbon_soft");
  const auto ribSoftFs = manifest.resolveFragmentSpirv("vfx_ribbon_soft");
  const auto copyVs = manifest.resolveVertexSpirv("temporal_antialiasing/composite");
  const auto copyFs = manifest.resolveFragmentSpirv("temporal_antialiasing/composite");
  REQUIRE(softVs.has_value());
  REQUIRE(softFs.has_value());
  REQUIRE(ribVs.has_value());
  REQUIRE(ribFs.has_value());
  REQUIRE(ribSoftVs.has_value());
  REQUIRE(ribSoftFs.has_value());
  REQUIRE(copyVs.has_value());
  REQUIRE(copyFs.has_value());
  host.setF2ShaderPaths(softVs->string(), softFs->string(), ribVs->string(), ribFs->string(), ribSoftVs->string(),
                        ribSoftFs->string(), copyVs->string(), copyFs->string());

  const auto meshVs = manifest.resolveVertexSpirv("vfx_mesh");
  const auto meshFs = manifest.resolveFragmentSpirv("vfx_mesh");
  REQUIRE(meshVs.has_value());
  REQUIRE(meshFs.has_value());
  host.setMeshShaderPaths(meshVs->string(), meshFs->string());

  const auto gpuSim = manifest.resolveComputeSpirv("vfx/gpu_sim");
  const auto gpuVs = manifest.resolveVertexSpirv("vfx_gpu_particle");
  const auto gpuFs = manifest.resolveFragmentSpirv("vfx_gpu_particle");
  if (gpuSim.has_value() && gpuVs.has_value() && gpuFs.has_value()) {
    host.setGpuShaderPaths(gpuSim->string(), gpuVs->string(), gpuFs->string());
  }
}

struct VfxRegressionHarness {
  static constexpr Extent2D kExtent{256, 256};

  std::unique_ptr<Device> device;
  std::optional<SceneRenderPipeline> pipeline;
  SceneRenderView view;
  std::unique_ptr<OffscreenTarget> offscreen;
  std::unique_ptr<Buffer> cameraBuf;
  std::unique_ptr<Sampler> matSampler;
  std::unique_ptr<SampledTexture> darkTex;
  std::unique_ptr<SampledTexture> flatNormalTex;
  std::unique_ptr<SampledTexture> whiteTex;
  std::unique_ptr<Material> backdropMat;
  std::optional<Mesh> backdropMesh;
  VfxHost vfxHost;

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

    auto offRes = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
    REQUIRE(offRes.isOk());
    offscreen = std::move(offRes.value());

    auto camRes = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
    REQUIRE(camRes.isOk());
    cameraBuf = std::move(camRes.value());

    auto sampRes = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
    REQUIRE(sampRes.isOk());
    matSampler = std::move(sampRes.value());

    const std::array<std::uint8_t, 4> darkPx{26, 30, 38, 255};
    const std::array<std::uint8_t, 4> normalPx{128, 128, 255, 255};
    const std::array<std::uint8_t, 4> whitePx{255, 255, 255, 255};
    darkTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, darkPx);
    flatNormalTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, normalPx);
    whiteTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, whitePx);

    auto matPipe = device->createPipeline({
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
    REQUIRE(matPipe.isOk());
    backdropMat = std::make_unique<Material>(
        std::move(matPipe.value()), MaterialPushConstantLayout::PbrDirectLit, darkTex.get(), matSampler.get(),
        std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.9f, MaterialEnvironmentBinding::None,
        flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());
    backdropMesh.emplace(createBackdropQuad(*device, 10.0f, 10.0f, -5.0f));

    configureVfxHostShaders(vfxHost, manifest);
  }

  PixelBuffer renderFrame(RenderPath path, std::span<const DrawItem> extraItems = {}) {
    const CameraRig cam = makeLookAt({0.0f, 0.5f, 4.8f}, {0.0f, 0.2f, -1.0f}, {0.0f, 1.0f, 0.0f});
    const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);
    const auto lightView = makeLookAt({4.0f, 12.0f, 4.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}).view;
    const auto lightProj = makeOrtho(10.0f, 10.0f, 1.0f, 30.0f);
    writeCameraUniform(*cameraBuf, pipeline->shadowLightSpaceBuffer(), cam, proj, lightView, lightProj);

    std::vector<DrawItem> items{
        {.mesh = &*backdropMesh, .material = backdropMat.get(), .objectToWorld = makeIdentity()}};
    for (const auto& extra : extraItems) {
      items.push_back(extra);
    }

    const bool needsDepth = vfxHost.needsSampleableDepth();
    const auto vfxInput = vfxHost.prepareForFrame(*device, cam.position, std::nullopt, kExtent, true);
    const PreparedLiveView prepared = pipeline->prepareLiveView(
        view, LiveViewPrepareInput{
                  .extent = kExtent,
                  .targetFormat = Format::Rgba8Unorm,
                  .renderPathRequest = path,
                  .camera = {.view = cam.view, .projection = proj, .worldMatrix = cam.world, .worldPosition = cam.position},
                  .hasDirectionalLight = true,
                  .drawItems = items,
                  .materialsAddedThisFrame = true,
                  .sceneGeneration = 1,
                  .enableDeferredPath = true,
                  .preserveSampleableDepth = needsDepth,
                  .hasVfxParticles = vfxInput.has_value(),
              });
    if (path == RenderPath::Deferred) {
      REQUIRE(prepared.deferredActive);
    }

    auto target = offscreen->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    static_cast<void>(pipeline->recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *cameraBuf,
            .outputTransformPipeline = *pipeline->outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = items,
            .shadowCasterDrawItems = items,
            .finalColorState = ResourceState::TransferSource,
            .vfxParticles = vfxInput ? &*vfxInput : nullptr,
        }));
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    return readbackPixelBuffer(*device, *target.value(), kExtent);
  }

  void shutdown() {
    vfxHost.releaseGpuResources(device.get());
    view.retire();
    if (pipeline) pipeline->shutdown();
    if (device) REQUIRE(device->waitIdle().isOk());
  }
};

[[nodiscard]] std::uint32_t countIlluminatedPixels(const PixelBuffer& img, std::uint8_t channelThreshold) {
  std::uint32_t count = 0U;
  for (std::size_t i = 0U; i < img.rgba8.size(); i += 4U) {
    const std::uint8_t peak = std::max({img.rgba8[i], img.rgba8[i + 1U], img.rgba8[i + 2U]});
    if (peak >= channelThreshold) ++count;
  }
  return count;
}

[[nodiscard]] VfxProgram makeGpuEmberRegressionProgram() {
  VfxProgram prog;
  prog.id = "gpu_indirect_regression";
  prog.defaultSeed = 2026U;
  prog.tickHz = 60U;

  VfxEmitterProgram em{};
  em.id = "gpu_embers";
  em.stableHash = computeVfxStableHash("gpu_embers");
  em.enabled = true;
  em.simulationTier = VfxSimulationTier::GpuCompute;
  em.space = VfxSimulationSpace::World;
  em.renderMode = VfxRenderMode::StretchedBillboard;
  em.blendMode = VfxBlendMode::Additive;
  em.proceduralShape = VfxProceduralShape::SparkStreak;
  em.capacity = 2048U;
  em.burstCount = 512U;
  em.ratePerSecond = 0.0f;
  em.emitShape = VfxEmitShape::Sphere;
  em.shapeRadius = 0.75f;
  em.speedMin = 0.8f;
  em.speedMax = 2.4f;
  em.lifeTicksMin = 45U;
  em.lifeTicksMax = 75U;
  em.sizeMin = 0.16f;
  em.sizeMax = 0.30f;
  em.stretchFactor = 0.045f;
  em.stretchMinLength = 0.06f;
  em.baseColorRgba = {1.0f, 0.55f, 0.14f, 1.0f};
  em.hdrIntensity = 4.2f;
  em.gravity = {0.0f, -1.6f, 0.0f};
  em.drag = 0.35f;
  em.turbulenceStrength = 2.2f;
  em.turbulenceFrequency = 0.8f;
  em.turbulenceScrollSpeed = 0.6f;
  em.vortexStrength = 2.5f;
  em.vortexPull = 0.35f;
  em.depthCollisionMode = VfxDepthCollisionMode::Bounce;
  em.depthCollisionThickness = 0.4f;
  em.collisionBounce = 0.5f;
  em.collisionFriction = 0.2f;
  em.sizeOverLifeLut.fill(1.0f);
  for (std::size_t i = 0U; i < kVfxCurveSampleCount; ++i) {
    em.colorOverLifeLut[i * 4U + 0U] = 1.0f;
    em.colorOverLifeLut[i * 4U + 1U] = 1.0f;
    em.colorOverLifeLut[i * 4U + 2U] = 1.0f;
    em.colorOverLifeLut[i * 4U + 3U] = 1.0f;
  }
  prog.emitters.push_back(std::move(em));
  REQUIRE(validateVfxProgram(prog).isOk());
  return prog;
}

}  // namespace

TEST_CASE("Spec 0292 R1 & R3: VfxHost full CPU VFX regression (sprites, soft, 3D mesh, ribbon, local light, live hot-reload) repeatability & Forward/Deferred parity (VVL=0)",
          "[image_regression][gpu][vfx_regression]") {
  VfxRegressionHarness h;
  h.init("Atlantis VFX Regression CPU + HotReload GPU Test");

  const auto captureInitialAndHotReload = [&](RenderPath path, PixelBuffer& outA, PixelBuffer& outB,
                                              PixelBuffer& outAfterBadReload, PixelBuffer& outReloaded) {
    h.vfxHost.clearInstances();
    const auto impactProgram = makeImpactMetalProgram(24U, 54U);
    const auto impactBytes = encodeVfxArtifact(impactProgram);
    REQUIRE(impactBytes.isOk());
    const auto impactHandle = h.vfxHost.registerProgramAvfx(impactBytes.value());
    REQUIRE(impactHandle.has_value());

    const auto debrisHandle = h.vfxHost.registerProgram(makeDebrisShatterProgram());
    const auto ribbonHandle = h.vfxHost.registerProgram(makeRibbonTrailProgram());
    REQUIRE(debrisHandle.has_value());
    REQUIRE(ribbonHandle.has_value());

    const auto impactInst = h.vfxHost.playLooping(*impactHandle, {.position = {0.0f, 0.2f, 0.0f}}, 42U, true);
    const auto debrisInst = h.vfxHost.playLooping(*debrisHandle, {.position = {-0.8f, 0.0f, 0.0f}}, 77U, true);
    const auto ribbonInst = h.vfxHost.playLooping(*ribbonHandle, {.position = {0.9f, 0.3f, 0.2f}}, 99U, true);
    REQUIRE(impactInst.has_value());
    REQUIRE(debrisInst.has_value());
    REQUIRE(ribbonInst.has_value());

    // Advance 10 deterministic ticks while sweeping ribbon emitter across camera view.
    for (int t = 0; t < 10; ++t) {
      const float angle = static_cast<float>(t) * 0.25f;
      REQUIRE(h.vfxHost.setTransform(*ribbonInst,
                                     {.position = {std::cos(angle) * 1.1f, 0.35f + std::sin(angle) * 0.3f, 0.2f}}));
      h.vfxHost.stepExactTicks(1U);
    }
    REQUIRE(h.vfxHost.snapshot().liveParticles > 40U);
    REQUIRE(h.vfxHost.snapshot().liveRibbonPoints >= 2U);

    outA = h.renderFrame(path);
    outB = h.renderFrame(path);

    // Spec 0292 R1: Malformed .avfx hot-reload must fail cleanly and leave rendered frame bit-identical.
    const std::array<std::byte, 8> malformedBytes{std::byte{0xDE}, std::byte{0xAD}, std::byte{0xBE}, std::byte{0xEF}};
    CHECK_FALSE(h.vfxHost.reloadProgramAvfx(*impactHandle, malformedBytes));
    outAfterBadReload = h.renderFrame(path);

    // Spec 0292 R1: Valid .avfx hot-reload swaps program atomically, keeps instance handle alive, and updates visuals.
    VfxProgram cyanImpact = makeImpactMetalProgram(16U, 42U);
    cyanImpact.id = "impact_metal_hotreloaded_cyan";
    for (auto& em : cyanImpact.emitters) {
      em.baseColorRgba = {0.10f, 0.85f, 1.0f, 1.0f};
      em.hdrIntensity = 5.5f;
    }
    const auto cyanBytes = encodeVfxArtifact(cyanImpact);
    REQUIRE(cyanBytes.isOk());
    REQUIRE(h.vfxHost.reloadProgramAvfx(*impactHandle, cyanBytes.value()));
    CHECK(h.vfxHost.evaluator().isHandleAlive(*impactInst));
    h.vfxHost.stepExactTicks(4U);
    outReloaded = h.renderFrame(path);

    REQUIRE(h.vfxHost.releaseProgram(*impactHandle));
    REQUIRE(h.vfxHost.releaseProgram(*debrisHandle));
    REQUIRE(h.vfxHost.releaseProgram(*ribbonHandle));
  };

  PixelBuffer fwdA, fwdB, fwdBad, fwdReloaded;
  PixelBuffer defA, defB, defBad, defReloaded;
  captureInitialAndHotReload(RenderPath::Forward, fwdA, fwdB, fwdBad, fwdReloaded);
  captureInitialAndHotReload(RenderPath::Deferred, defA, defB, defBad, defReloaded);

  // Exact repeatability on both render paths.
  CHECK(compareBuffers(fwdA, fwdB).maxChannelDiff == 0U);
  CHECK(compareBuffers(defA, defB).maxChannelDiff == 0U);
  CHECK(compareBuffers(fwdA, fwdBad).maxChannelDiff == 0U);
  CHECK(compareBuffers(defA, defBad).maxChannelDiff == 0U);

  // Non-empty illuminated VFX output & close Forward vs Deferred visual parity.
  CHECK(countIlluminatedPixels(fwdA, 140U) > 300U);
  CHECK(countIlluminatedPixels(defA, 140U) > 300U);
  const ComparisonReport fwdVsDef = compareBuffers(fwdA, defA);
  INFO("CPU VFX Forward vs Deferred meanAbsoluteDiff=" << fwdVsDef.meanAbsoluteDiff
                                                       << " maxChannelDiff=" << fwdVsDef.maxChannelDiff);
  CHECK(fwdVsDef.meanAbsoluteDiff < 6.0);

  // Hot-reload visibly updates pixels on BOTH Forward and Deferred.
  const ComparisonReport fwdReloadDelta = compareBuffers(fwdA, fwdReloaded);
  const ComparisonReport defReloadDelta = compareBuffers(defA, defReloaded);
  INFO("Hot-reload Forward delta maxChannelDiff=" << fwdReloadDelta.maxChannelDiff
                                                  << " Deferred maxChannelDiff=" << defReloadDelta.maxChannelDiff);
  CHECK(fwdReloadDelta.maxChannelDiff > 40U);
  CHECK(defReloadDelta.maxChannelDiff > 40U);
  CHECK(countIlluminatedPixels(fwdReloaded, 140U) > 200U);
  CHECK(countIlluminatedPixels(defReloaded, 140U) > 200U);

  h.shutdown();
}

TEST_CASE("Spec 0292 R2 & R3: VfxHost GPU Compute alive-list compaction & vkCmdDrawIndexedIndirect regression across Forward & Deferred (VVL=0)",
          "[image_regression][gpu][vfx_regression]") {
  VfxRegressionHarness h;
  h.init("Atlantis VFX Regression GPU Indirect Compute Test");
  REQUIRE(h.device->computeCapabilities().supported);

  const auto gpuProg = makeGpuEmberRegressionProgram();
  const auto gpuAvfx = encodeVfxArtifact(gpuProg);
  REQUIRE(gpuAvfx.isOk());
  const auto progHandle = h.vfxHost.registerProgramAvfx(gpuAvfx.value());
  REQUIRE(progHandle.has_value());

  const auto runSequence = [&](RenderPath path) -> PixelBuffer {
    h.vfxHost.clearInstances();
    const auto inst = h.vfxHost.playOneShot(*progHandle, {.position = {0.0f, 0.1f, 0.2f}}, 1337U, true);
    REQUIRE(inst.has_value());
    PixelBuffer last;
    for (int f = 0; f < 3; ++f) {
      h.vfxHost.stepExactTicks(2U);
      last = h.renderFrame(path);
    }
    return last;
  };

  const PixelBuffer fwd1 = runSequence(RenderPath::Forward);
  const PixelBuffer fwd2 = runSequence(RenderPath::Forward);
  const PixelBuffer def1 = runSequence(RenderPath::Deferred);

  CHECK(countIlluminatedPixels(fwd1, 150U) > 150U);
  CHECK(countIlluminatedPixels(def1, 150U) > 150U);

  // Replay consistency (allow <=2 LSB for FP16 parallel atomic additive blending order).
  const ComparisonReport replayDiff = compareBuffers(fwd1, fwd2);
  INFO("GPU Indirect replay meanAbsoluteDiff=" << replayDiff.meanAbsoluteDiff
                                               << " maxChannelDiff=" << replayDiff.maxChannelDiff);
  CHECK(replayDiff.maxChannelDiff <= 2U);
  CHECK(replayDiff.meanAbsoluteDiff < 0.1);

  // Forward vs Deferred parity for GPU indirect particles.
  const ComparisonReport fwdVsDef = compareBuffers(fwd1, def1);
  INFO("GPU Indirect Forward vs Deferred meanAbsoluteDiff=" << fwdVsDef.meanAbsoluteDiff
                                                            << " maxChannelDiff=" << fwdVsDef.maxChannelDiff);
  CHECK(fwdVsDef.meanAbsoluteDiff < 6.0);

  h.shutdown();
}

TEST_CASE("Spec 0302 R2 & R5: VfxHost live GPU pool migration preserves burst-only A across growth, isolated hot-reload of B, 40x B cycling (0 reallocs), and ShaderLoadFailed CPU fallback (VVL=0)",
          "[image_regression][gpu][vfx_regression]") {
  VfxRegressionHarness h;
  h.init("Atlantis VFX Spec 0302 Pool Migration & Fallback GPU Test");
  REQUIRE(h.device->computeCapabilities().supported);

  auto countHalfIlluminated = [](const PixelBuffer& img, bool leftHalf, std::uint8_t threshold) -> std::uint32_t {
    std::uint32_t count = 0U;
    const std::uint32_t xBegin = leftHalf ? 0U : (img.width / 2U);
    const std::uint32_t xEnd = leftHalf ? (img.width / 2U) : img.width;
    for (std::uint32_t y = 0U; y < img.height; ++y) {
      for (std::uint32_t x = xBegin; x < xEnd; ++x) {
        const std::size_t idx = (static_cast<std::size_t>(y) * img.width + x) * 4U;
        const std::uint8_t peak = std::max({img.rgba8[idx], img.rgba8[idx + 1U], img.rgba8[idx + 2U]});
        if (peak >= threshold) ++count;
      }
    }
    return count;
  };

  // Program A: burst-only 256 red-orange GPU embers (capacity 512, life 120 ticks) placed on the LEFT side.
  // Because ratePerSecond == 0 and burstCount fires only at tick 0, any unwanted reset of A after tick 0
  // would wipe its 256 live particles permanently and make the left half go dark!
  VfxProgram progA = makeGpuEmberRegressionProgram();
  progA.id = "gpu_persistent_a";
  progA.emitters[0].capacity = 512U;
  progA.emitters[0].burstCount = 256U;
  progA.emitters[0].ratePerSecond = 0.0f;
  progA.emitters[0].emitDurationTicks = 0U;
  progA.emitters[0].lifeTicksMin = 120U;
  progA.emitters[0].lifeTicksMax = 120U;
  progA.emitters[0].speedMin = 0.1f;
  progA.emitters[0].speedMax = 0.4f;
  progA.emitters[0].gravity = {0.0f, 0.0f, 0.0f};
  progA.emitters[0].turbulenceStrength = 0.2f;
  progA.emitters[0].vortexStrength = 0.0f;
  progA.emitters[0].baseColorRgba = {1.0f, 0.45f, 0.10f, 1.0f};
  REQUIRE(validateVfxProgram(progA).isOk());

  // Program B: cyan GPU embers (capacity 640) placed on the RIGHT side.
  VfxProgram progB = progA;
  progB.id = "gpu_transient_b";
  progB.emitters[0].capacity = 640U;
  progB.emitters[0].burstCount = 192U;
  progB.emitters[0].baseColorRgba = {0.10f, 0.85f, 1.0f, 1.0f};
  REQUIRE(validateVfxProgram(progB).isOk());

  const auto handleA = h.vfxHost.registerProgram(progA);
  const auto handleB = h.vfxHost.registerProgram(progB);
  REQUIRE(handleA.has_value());
  REQUIRE(handleB.has_value());

  // Run full pool growth migration, isolated hot-reload of B, and 40x B cycling on BOTH Forward and Deferred (VVL=0).
  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    h.vfxHost.releaseGpuResources(h.device.get());
    h.vfxHost.clearInstances();
    REQUIRE(h.vfxHost.reloadProgram(*handleB, progB));

    const auto instA = h.vfxHost.playOneShot(*handleA, {.position = {-1.1f, 0.1f, 0.2f}}, 101U, true);
    REQUIRE(instA.has_value());
    h.vfxHost.stepExactTicks(1U);
    const PixelBuffer frameA0 = h.renderFrame(path);
    CHECK(countHalfIlluminated(frameA0, true, 140U) > 80U);
    CHECK(h.vfxHost.stats().gpuPoolCapacity == 1024U);
    CHECK(h.vfxHost.stats().gpuPoolReallocCount == 0U);

    // Advance A by 1 tick so its burst is fully spent (pendingSpawnCount == 0).
    h.vfxHost.stepExactTicks(1U);
    (void)h.renderFrame(path);

    // Spawn TWO B instances (640 + 640 = 1280) alongside A (512) -> total 1792 > 1024 forces REAL buffer growth + migration!
    const auto instB1 = h.vfxHost.playOneShot(*handleB, {.position = {1.1f, 0.1f, 0.2f}}, 201U, true);
    const auto instB2 = h.vfxHost.playOneShot(*handleB, {.position = {1.1f, 0.4f, 0.2f}}, 202U, true);
    REQUIRE(instB1.has_value());
    REQUIRE(instB2.has_value());
    h.vfxHost.stepExactTicks(1U);
    const PixelBuffer frameAfterGrow = h.renderFrame(path);
    CHECK(h.vfxHost.stats().gpuPoolCapacity >= 1792U);
    CHECK(h.vfxHost.stats().gpuPoolReallocCount == 1U);
    // BOTH left half (migrated persistent A) and right half (fresh B) must be brightly illuminated!
    CHECK(countHalfIlluminated(frameAfterGrow, true, 140U) > 80U);
    CHECK(countHalfIlluminated(frameAfterGrow, false, 140U) > 80U);

    // Isolated hot-reload of program B must NOT reset persistent A's GPU pool slot!
    VfxProgram progBGreen = progB;
    progBGreen.emitters[0].baseColorRgba = {0.20f, 1.0f, 0.25f, 1.0f};
    REQUIRE(h.vfxHost.reloadProgram(*handleB, progBGreen));
    h.vfxHost.stepExactTicks(1U);
    const PixelBuffer frameAfterHotReloadB = h.renderFrame(path);
    CHECK(countHalfIlluminated(frameAfterHotReloadB, true, 140U) > 80U);
    CHECK(countHalfIlluminated(frameAfterHotReloadB, false, 140U) > 80U);

    // Cycle B 40 times (kill + spawn) while A stays alive: pool high-water must stay bounded with ZERO new reallocations!
    REQUIRE(h.vfxHost.stop(*instB1, VfxStopMode::Kill));
    REQUIRE(h.vfxHost.stop(*instB2, VfxStopMode::Kill));
    h.vfxHost.stepExactTicks(1U);
    (void)h.renderFrame(path);
    const std::uint32_t reallocsAfterGrow = h.vfxHost.stats().gpuPoolReallocCount;
    for (std::uint32_t iter = 0U; iter < 40U; ++iter) {
      const auto tmpB = h.vfxHost.playOneShot(*handleB, {.position = {1.1f, 0.1f, 0.2f}}, 300U + iter, true);
      REQUIRE(tmpB.has_value());
      h.vfxHost.stepExactTicks(1U);
      (void)h.renderFrame(path);
      REQUIRE(h.vfxHost.stop(*tmpB, VfxStopMode::Kill));
      h.vfxHost.stepExactTicks(1U);
      (void)h.renderFrame(path);
    }
    const auto steadyStats = h.vfxHost.stats();
    CHECK(steadyStats.gpuPoolReallocCount == reallocsAfterGrow);
    CHECK(steadyStats.gpuPoolHighWater <= 1792U);
    // A's particles are still alive (~85 ticks < 120 life) on the left half!
    const PixelBuffer frameSteadyEnd = h.renderFrame(path);
    CHECK(countHalfIlluminated(frameSteadyEnd, true, 140U) > 60U);
  }

  // Spec 0302 R5: Invalid GPU shader path triggers automatic CPU fallback and renders visibly on the very first frame!
  h.vfxHost.releaseGpuResources(h.device.get());
  h.vfxHost.clearInstances();
  h.vfxHost.setGpuShaderPaths("nonexistent_vfx_gpu_sim.comp.spv", "nonexistent_vfx_gpu.vert.spv",
                              "nonexistent_vfx_gpu.frag.spv");
  const auto fbInst = h.vfxHost.playOneShot(*handleA, {.position = {0.0f, 0.1f, 0.2f}}, 777U, true);
  REQUIRE(fbInst.has_value());
  h.vfxHost.stepExactTicks(3U);
  const PixelBuffer fallbackImg = h.renderFrame(RenderPath::Deferred);
  const auto fbStats = h.vfxHost.stats();
  CHECK(fbStats.gpuFallbackReason == VfxGpuFallbackReason::ShaderLoadFailed);
  CHECK(fbStats.cpuLiveParticles == 256U);
  CHECK(fbStats.gpuEstimatedLiveParticles == 0U);
  CHECK(countIlluminatedPixels(fallbackImg, 120U) > 80U);

  REQUIRE(h.vfxHost.releaseProgram(*handleA));
  REQUIRE(h.vfxHost.releaseProgram(*handleB));
  h.shutdown();
}

namespace {

[[nodiscard]] std::array<float, 3> sampleRegionMeanRgb(const PixelBuffer& img, std::uint32_t x0, std::uint32_t y0,
                                                       std::uint32_t x1, std::uint32_t y1) {
  double sumR = 0.0;
  double sumG = 0.0;
  double sumB = 0.0;
  std::uint64_t n = 0U;
  const std::uint32_t xe = std::min(x1, img.width);
  const std::uint32_t ye = std::min(y1, img.height);
  for (std::uint32_t y = y0; y < ye; ++y) {
    for (std::uint32_t x = x0; x < xe; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * img.width + x) * 4U;
      sumR += img.rgba8[idx + 0U];
      sumG += img.rgba8[idx + 1U];
      sumB += img.rgba8[idx + 2U];
      ++n;
    }
  }
  if (n == 0U) return {0.0f, 0.0f, 0.0f};
  return {static_cast<float>(sumR / static_cast<double>(n)), static_cast<float>(sumG / static_cast<double>(n)),
          static_cast<float>(sumB / static_cast<double>(n))};
}

[[nodiscard]] std::uint32_t countRegionIlluminated(const PixelBuffer& img, std::uint32_t x0, std::uint32_t y0,
                                                   std::uint32_t x1, std::uint32_t y1, std::uint8_t threshold) {
  std::uint32_t count = 0U;
  const std::uint32_t xe = std::min(x1, img.width);
  const std::uint32_t ye = std::min(y1, img.height);
  for (std::uint32_t y = y0; y < ye; ++y) {
    for (std::uint32_t x = x0; x < xe; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * img.width + x) * 4U;
      const std::uint8_t peak = std::max({img.rgba8[idx], img.rgba8[idx + 1U], img.rgba8[idx + 2U]});
      if (peak >= threshold) ++count;
    }
  }
  return count;
}

[[nodiscard]] std::vector<std::uint8_t> makeColorCoded4x2FlipbookRgba8() {
  constexpr std::uint32_t kCellW = 32U;
  constexpr std::uint32_t kCellH = 32U;
  constexpr std::uint32_t kCols = 4U;
  constexpr std::uint32_t kRows = 2U;
  constexpr std::uint32_t kWidth = kCellW * kCols;
  constexpr std::uint32_t kHeight = kCellH * kRows;
  // 8 unmistakable cell colors: 0=Red, 1=Green, 2=Blue, 3=Yellow, 4=Cyan, 5=Magenta, 6=Orange, 7=White.
  constexpr std::array<std::array<std::uint8_t, 4>, 8> kCells{{
      {255, 20, 20, 255},
      {20, 255, 20, 255},
      {20, 40, 255, 255},
      {255, 255, 20, 255},
      {20, 255, 255, 255},
      {255, 20, 255, 255},
      {255, 140, 20, 255},
      {255, 255, 255, 255},
  }};
  std::vector<std::uint8_t> rgba(static_cast<std::size_t>(kWidth) * kHeight * 4U, 255U);
  for (std::uint32_t y = 0U; y < kHeight; ++y) {
    const std::uint32_t row = y / kCellH;
    for (std::uint32_t x = 0U; x < kWidth; ++x) {
      const std::uint32_t col = x / kCellW;
      const auto& c = kCells[row * kCols + col];
      const std::size_t idx = (static_cast<std::size_t>(y) * kWidth + x) * 4U;
      rgba[idx + 0U] = c[0];
      rgba[idx + 1U] = c[1];
      rgba[idx + 2U] = c[2];
      rgba[idx + 3U] = c[3];
    }
  }
  return rgba;
}

[[nodiscard]] VfxProgram makeStationaryGpuFlipbookProgram(std::uint32_t textureHandle, float flipbookFps,
                                                          bool flipbookBlend, std::uint32_t lifeTicks = 48U) {
  VfxProgram prog;
  prog.id = "gpu_flipbook_test";
  prog.defaultSeed = 404U;
  prog.tickHz = 60U;

  VfxEmitterProgram em{};
  em.id = "gpu_sprite";
  em.stableHash = computeVfxStableHash("gpu_sprite");
  em.enabled = true;
  em.simulationTier = VfxSimulationTier::GpuCompute;
  em.space = VfxSimulationSpace::World;
  em.renderMode = VfxRenderMode::Billboard;
  em.blendMode = VfxBlendMode::PremultipliedAlpha;
  em.proceduralShape = VfxProceduralShape::Texture;
  em.textureSlotIndex = textureHandle;
  em.flipbookCols = 4U;
  em.flipbookRows = 2U;
  em.flipbookFps = flipbookFps;
  em.flipbookBlend = flipbookBlend;
  em.capacity = 8U;
  em.burstCount = 1U;
  em.ratePerSecond = 0.0f;
  em.emitDurationTicks = 0U;
  em.emitShape = VfxEmitShape::Point;
  em.shapeRadius = 0.0f;
  em.speedMin = 0.0f;
  em.speedMax = 0.0f;
  em.lifeTicksMin = lifeTicks;
  em.lifeTicksMax = lifeTicks;
  em.sizeMin = 1.6f;
  em.sizeMax = 1.6f;
  em.baseColorRgba = {1.0f, 1.0f, 1.0f, 1.0f};
  em.hdrIntensity = 2.0f;
  em.gravity = {0.0f, 0.0f, 0.0f};
  em.lightingInfluence = 0.0f;
  em.fogInfluence = 0.0f;
  em.sizeOverLifeLut.fill(1.0f);
  for (std::size_t i = 0U; i < kVfxCurveSampleCount; ++i) {
    em.colorOverLifeLut[i * 4U + 0U] = 1.0f;
    em.colorOverLifeLut[i * 4U + 1U] = 1.0f;
    em.colorOverLifeLut[i * 4U + 2U] = 1.0f;
    em.colorOverLifeLut[i * 4U + 3U] = 1.0f;
  }
  prog.emitters.push_back(std::move(em));
  REQUIRE(validateVfxProgram(prog).isOk());
  return prog;
}

}  // namespace

TEST_CASE("Spec 0323 R2 & R4: GPU Compute textured 4x2 Flipbook (lifetime & FPS, blend off/on), multi-texture Nearest/Linear batching & hot-reload (VVL=0)",
          "[image_regression][gpu][vfx_regression]") {
  VfxRegressionHarness h;
  h.init("Atlantis VFX Spec 0323 GPU Flipbook & Textures Test");
  REQUIRE(h.device->computeCapabilities().supported);

  const std::vector<std::uint8_t> atlasRgba = makeColorCoded4x2FlipbookRgba8();
  const auto atlasTex = h.vfxHost.registerTextureRgba8(128U, 64U, atlasRgba, /*nearestFilter=*/true);
  REQUIRE(atlasTex.has_value());

  std::vector<std::uint8_t> cyanRgba(16U * 16U * 4U);
  for (std::size_t i = 0U; i < cyanRgba.size(); i += 4U) {
    cyanRgba[i + 0U] = 20U;
    cyanRgba[i + 1U] = 245U;
    cyanRgba[i + 2U] = 255U;
    cyanRgba[i + 3U] = 255U;
  }
  const auto cyanTex = h.vfxHost.registerTextureRgba8(16U, 16U, cyanRgba, /*nearestFilter=*/false);
  REQUIRE(cyanTex.has_value());

  const VfxTransform centerXf{.position = {0.0f, 0.25f, 0.0f}, .normal = {0.0f, 1.0f, 0.0f}, .scale = 1.0f};

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    // 1. Lifetime-mapped Flipbook (flipbookFps == 0, flipbookBlend == false): advances through cells 0->1->2->5->7.
    {
      h.vfxHost.clearInstances();
      const auto progH =
          h.vfxHost.registerProgram(makeStationaryGpuFlipbookProgram(*atlasTex, 0.0f, /*flipbookBlend=*/false, 48U));
      REQUIRE(progH.has_value());
      const auto inst = h.vfxHost.playOneShot(*progH, centerXf, 11U, true);
      REQUIRE(inst.has_value());

      auto stepToTick = [&](int& curTick, int targetTick) -> PixelBuffer {
        PixelBuffer out;
        while (curTick < targetTick) {
          h.vfxHost.stepExactTicks(1U);
          out = h.renderFrame(path);
          ++curTick;
        }
        return out;
      };

      int tick = -1;
      const PixelBuffer f1 = stepToTick(tick, 1);    // u = 1/48 -> cell 0 (Red)
      const PixelBuffer f8 = stepToTick(tick, 8);    // u = 8/48 -> cell 1 (Green)
      const PixelBuffer f14 = stepToTick(tick, 14);  // u = 14/48 -> cell 2 (Blue)
      const PixelBuffer f32 = stepToTick(tick, 32);  // u = 32/48 -> cell 5 (Magenta)
      const PixelBuffer f44 = stepToTick(tick, 44);  // u = 44/48 -> cell 7 (White)

      const auto c1 = sampleRegionMeanRgb(f1, 118U, 118U, 138U, 138U);
      const auto c8 = sampleRegionMeanRgb(f8, 118U, 118U, 138U, 138U);
      const auto c14 = sampleRegionMeanRgb(f14, 118U, 118U, 138U, 138U);
      const auto c32 = sampleRegionMeanRgb(f32, 118U, 118U, 138U, 138U);
      const auto c44 = sampleRegionMeanRgb(f44, 118U, 118U, 138U, 138U);

      INFO("Lifetime Flipbook (blend=off) c1=" << c1[0] << "," << c1[1] << "," << c1[2] << " c8=" << c8[0] << ","
                                              << c8[1] << "," << c8[2] << " c14=" << c14[0] << "," << c14[1] << ","
                                              << c14[2] << " c32=" << c32[0] << "," << c32[1] << "," << c32[2]
                                              << " c44=" << c44[0] << "," << c44[1] << "," << c44[2]);
      // Cell 0 = Red
      CHECK(c1[0] > 180.0f);
      CHECK(c1[1] < 80.0f);
      CHECK(c1[2] < 80.0f);
      // Cell 1 = Green
      CHECK(c8[1] > 180.0f);
      CHECK(c8[0] < 80.0f);
      CHECK(c8[2] < 80.0f);
      // Cell 2 = Blue
      CHECK(c14[2] > 180.0f);
      CHECK(c14[0] < 80.0f);
      CHECK(c14[1] < 100.0f);
      // Cell 5 = Magenta
      CHECK(c32[0] > 180.0f);
      CHECK(c32[2] > 180.0f);
      CHECK(c32[1] < 80.0f);
      // Cell 7 = White (no wrap back to Red)
      CHECK(c44[0] > 180.0f);
      CHECK(c44[1] > 180.0f);
      CHECK(c44[2] > 180.0f);

      REQUIRE(h.vfxHost.releaseProgram(*progH));
    }

    // 2. Lifetime-mapped Flipbook with flipbookBlend == true clamps final cell without wrapping to cell 0 (Red).
    {
      h.vfxHost.clearInstances();
      const auto progH =
          h.vfxHost.registerProgram(makeStationaryGpuFlipbookProgram(*atlasTex, 0.0f, /*flipbookBlend=*/true, 48U));
      REQUIRE(progH.has_value());
      REQUIRE(h.vfxHost.playOneShot(*progH, centerXf, 12U, true).has_value());
      PixelBuffer f46;
      for (int t = 0; t <= 46; ++t) {
        h.vfxHost.stepExactTicks(1U);
        f46 = h.renderFrame(path);
      }
      // u = 46/48 -> exact = 6.708 -> blends cell 6 (Orange) & cell 7 (White): all channels stay bright!
      const auto c46 = sampleRegionMeanRgb(f46, 118U, 118U, 138U, 138U);
      INFO("Lifetime Flipbook (blend=on) tick 46 rgb=" << c46[0] << "," << c46[1] << "," << c46[2]);
      CHECK(c46[0] > 180.0f);
      CHECK(c46[1] > 160.0f);
      CHECK(c46[2] > 130.0f);
      REQUIRE(h.vfxHost.releaseProgram(*progH));
    }

    // 3. FPS-driven Flipbook (10 FPS -> 6 ticks/frame) at half-frame tick 3 (age = 0.05 s, exact = 0.5):
    //    blend == false must stay crisp Cell 0 Red; blend == true must cross-fade Cell 0 Red + Cell 1 Green!
    {
      auto runFpsHalfFrame = [&](bool blend) -> std::array<float, 3> {
        h.vfxHost.clearInstances();
        const auto progH = h.vfxHost.registerProgram(makeStationaryGpuFlipbookProgram(*atlasTex, 10.0f, blend, 48U));
        REQUIRE(progH.has_value());
        REQUIRE(h.vfxHost.playOneShot(*progH, centerXf, 13U, true).has_value());
        PixelBuffer frame;
        for (int t = 0; t <= 3; ++t) {
          h.vfxHost.stepExactTicks(1U);
          frame = h.renderFrame(path);
        }
        const auto rgb = sampleRegionMeanRgb(frame, 118U, 118U, 138U, 138U);
        REQUIRE(h.vfxHost.releaseProgram(*progH));
        return rgb;
      };
      const auto crispRgb = runFpsHalfFrame(false);
      const auto blendedRgb = runFpsHalfFrame(true);
      INFO("FPS Flipbook tick 3 crisp=" << crispRgb[0] << "," << crispRgb[1] << "," << crispRgb[2]
                                        << " blended=" << blendedRgb[0] << "," << blendedRgb[1] << ","
                                        << blendedRgb[2]);
      CHECK(crispRgb[0] > 180.0f);
      CHECK(crispRgb[1] < 80.0f);
      CHECK(blendedRgb[0] > 140.0f);
      CHECK(blendedRgb[1] > 140.0f);
      CHECK(blendedRgb[2] < 80.0f);
    }

    // 4. Simultaneous dual-texture GPU batching (Nearest atlas + Linear cyan) & live texture hot-reload.
    {
      h.vfxHost.clearInstances();
      VfxProgram progLeft = makeStationaryGpuFlipbookProgram(*atlasTex, 0.0f, false, 60U);
      progLeft.id = "gpu_multi_tex_left";
      progLeft.emitters[0].sizeMin = 1.2f;
      progLeft.emitters[0].sizeMax = 1.2f;

      VfxProgram progRight = makeStationaryGpuFlipbookProgram(*cyanTex, 0.0f, false, 60U);
      progRight.id = "gpu_multi_tex_right";
      progRight.emitters[0].flipbookCols = 1U;
      progRight.emitters[0].flipbookRows = 1U;
      progRight.emitters[0].sizeMin = 1.2f;
      progRight.emitters[0].sizeMax = 1.2f;

      const auto hLeft = h.vfxHost.registerProgram(progLeft);
      const auto hRight = h.vfxHost.registerProgram(progRight);
      REQUIRE(hLeft.has_value());
      REQUIRE(hRight.has_value());
      REQUIRE(h.vfxHost.playOneShot(*hLeft, {.position = {-1.05f, 0.25f, 0.0f}}, 21U, true).has_value());
      REQUIRE(h.vfxHost.playOneShot(*hRight, {.position = {1.05f, 0.25f, 0.0f}}, 22U, true).has_value());

      h.vfxHost.stepExactTicks(1U);
      (void)h.renderFrame(path);
      h.vfxHost.stepExactTicks(1U);
      const PixelBuffer dualFrame = h.renderFrame(path);

      // Left particle projects around x ~ 66, y ~ 128; right particle projects around x ~ 190, y ~ 128.
      const auto leftRgb = sampleRegionMeanRgb(dualFrame, 56U, 118U, 76U, 138U);
      const auto rightRgb = sampleRegionMeanRgb(dualFrame, 180U, 118U, 200U, 138U);
      INFO("Dual-tex GPU batch left=" << leftRgb[0] << "," << leftRgb[1] << "," << leftRgb[2]
                                      << " right=" << rightRgb[0] << "," << rightRgb[1] << "," << rightRgb[2]);
      CHECK(leftRgb[0] > 180.0f);
      CHECK(leftRgb[1] < 80.0f);
      CHECK(rightRgb[1] > 170.0f);
      CHECK(rightRgb[2] > 180.0f);
      CHECK(rightRgb[0] < 80.0f);

      // Hot-reload left program to bind cyanTex (1x1) and verify live texture switch.
      VfxProgram progLeftCyan = progLeft;
      progLeftCyan.emitters[0].textureSlotIndex = *cyanTex;
      progLeftCyan.emitters[0].flipbookCols = 1U;
      progLeftCyan.emitters[0].flipbookRows = 1U;
      REQUIRE(h.vfxHost.reloadProgram(*hLeft, std::move(progLeftCyan)));
      h.vfxHost.stepExactTicks(1U);
      const PixelBuffer reloadedFrame = h.renderFrame(path);
      const auto leftReloadedRgb = sampleRegionMeanRgb(reloadedFrame, 56U, 118U, 76U, 138U);
      CHECK(leftReloadedRgb[1] > 170.0f);
      CHECK(leftReloadedRgb[2] > 180.0f);
      CHECK(leftReloadedRgb[0] < 80.0f);

      REQUIRE(h.vfxHost.releaseProgram(*hLeft));
      REQUIRE(h.vfxHost.releaseProgram(*hRight));
    }
  }

  CHECK(h.vfxHost.releaseTexture(*atlasTex, h.device.get()));
  CHECK(h.vfxHost.releaseTexture(*cyanTex, h.device.get()));
  h.shutdown();
}

TEST_CASE("Spec 0323 R3 & R4: GPU Compute swept depth-buffer collision (anti-tunnel Bounce, Kill, rest settling & foreground-occluder guard) across Forward & Deferred (VVL=0)",
          "[image_regression][gpu][vfx_regression]") {
  VfxRegressionHarness h;
  h.init("Atlantis VFX Spec 0323 GPU Depth Collision Test");
  REQUIRE(h.device->computeCapabilities().supported);

  // Horizontal opaque floor at y = -0.50 viewed at shallow ~11.8 deg camera angle (1/sin ~ 4.9x view-ray stretch).
  Mesh floorMesh = createHorizontalFloorQuad(*h.device, 4.5f, -3.5f, 2.5f, -0.50f);
  const std::array<DrawItem, 1> floorOnly{{
      {.mesh = &floorMesh, .material = h.backdropMat.get(), .objectToWorld = makeIdentity()},
  }};

  // Foreground opaque vertical occluder on the left half at z = +2.2 (3.2 m closer than the z = -1.0 stream).
  Mesh occluderMesh = createVerticalQuad(*h.device, -1.8f, -0.15f, -1.5f, 1.8f, 2.2f);
  const std::array<DrawItem, 1> occluderOnly{{
      {.mesh = &occluderMesh, .material = h.backdropMat.get(), .objectToWorld = makeIdentity()},
  }};

  auto makeFallingGpuProg = [](VfxDepthCollisionMode mode, float speed, float bounce, float thickness,
                               float size = 0.28f) -> VfxProgram {
    VfxProgram prog;
    prog.id = "gpu_depth_col_test";
    prog.defaultSeed = 505U;
    prog.tickHz = 60U;

    VfxEmitterProgram em{};
    em.id = "gpu_drop";
    em.stableHash = computeVfxStableHash("gpu_drop");
    em.enabled = true;
    em.simulationTier = VfxSimulationTier::GpuCompute;
    em.space = VfxSimulationSpace::World;
    em.renderMode = VfxRenderMode::Billboard;
    em.blendMode = VfxBlendMode::Additive;
    em.proceduralShape = VfxProceduralShape::SoftRadialGlow;
    em.capacity = 64U;
    em.burstCount = 24U;
    em.ratePerSecond = 0.0f;
    em.emitDurationTicks = 0U;
    em.emitShape = VfxEmitShape::Cone;
    em.coneAngleRadians = 0.05f;
    em.shapeRadius = 0.08f;
    em.speedMin = speed;
    em.speedMax = speed;
    em.lifeTicksMin = 90U;
    em.lifeTicksMax = 90U;
    em.sizeMin = size;
    em.sizeMax = size;
    em.baseColorRgba = {1.0f, 0.55f, 0.12f, 1.0f};
    em.hdrIntensity = 4.5f;
    em.gravity = {0.0f, -9.8f, 0.0f};
    em.drag = 0.0f;
    em.collisionMode = VfxCollisionMode::None;
    em.depthCollisionMode = mode;
    em.depthCollisionThickness = thickness;
    em.collisionRadius = 0.05f;
    em.collisionBounce = bounce;
    em.collisionFriction = 0.15f;
    em.sizeOverLifeLut.fill(1.0f);
    for (std::size_t i = 0U; i < kVfxCurveSampleCount; ++i) {
      em.colorOverLifeLut[i * 4U + 0U] = 1.0f;
      em.colorOverLifeLut[i * 4U + 1U] = 1.0f;
      em.colorOverLifeLut[i * 4U + 2U] = 1.0f;
      em.colorOverLifeLut[i * 4U + 3U] = 1.0f;
    }
    prog.emitters.push_back(std::move(em));
    REQUIRE(validateVfxProgram(prog).isOk());
    return prog;
  };

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    // 1. Swept anti-tunneling Bounce vs Off vs Kill on high-speed downward particles (10 m/s, thickness 0.14 m).
    //    At 11.8 deg grazing angle, a single 0.167 m drop spans ~0.82 m along the view ray >> 0.14 m thickness,
    //    so only swept sub-stepping reliably catches the floor contact!
    const VfxTransform dropXf{.position = {0.0f, 0.45f, 0.0f}, .normal = {0.0f, -1.0f, 0.0f}, .scale = 1.0f};
    auto runDrop = [&](VfxDepthCollisionMode mode, int targetTick) -> PixelBuffer {
      h.vfxHost.clearInstances();
      const auto ph = h.vfxHost.registerProgram(makeFallingGpuProg(mode, 10.0f, 0.78f, 0.14f));
      REQUIRE(ph.has_value());
      REQUIRE(h.vfxHost.playOneShot(*ph, dropXf, 301U, true).has_value());
      PixelBuffer out;
      for (int t = 0; t <= targetTick; ++t) {
        h.vfxHost.stepExactTicks(1U);
        out = h.renderFrame(path, floorOnly);
      }
      REQUIRE(h.vfxHost.releaseProgram(*ph));
      return out;
    };

    const PixelBuffer preHitKill = runDrop(VfxDepthCollisionMode::Kill, 2);
    const PixelBuffer postOff = runDrop(VfxDepthCollisionMode::Off, 12);
    const PixelBuffer postBounce = runDrop(VfxDepthCollisionMode::Bounce, 12);
    const PixelBuffer postKill = runDrop(VfxDepthCollisionMode::Kill, 12);

    const std::uint32_t pxPreKill = countRegionIlluminated(preHitKill, 64U, 40U, 192U, 190U, 140U);
    const std::uint32_t pxPostOff = countRegionIlluminated(postOff, 64U, 40U, 192U, 190U, 140U);
    const std::uint32_t pxPostBounce = countRegionIlluminated(postBounce, 64U, 40U, 192U, 190U, 140U);
    const std::uint32_t pxPostKill = countRegionIlluminated(postKill, 64U, 40U, 192U, 190U, 140U);
    INFO("Swept depth drop preKill=" << pxPreKill << " postOff=" << pxPostOff << " postBounce=" << pxPostBounce
                                     << " postKill=" << pxPostKill);
    CHECK(pxPreKill > 120U);
    CHECK(pxPostOff < 15U);     // Without depth collision, fast particles tunnel below the opaque floor.
    CHECK(pxPostBounce > 120U); // Swept Bounce catches the thin floor and rebounds particles back into view.
    CHECK(pxPostKill < 15U);    // Swept Kill eliminates particles cleanly on floor contact.

    // 2. Low-bounce rest settling: particles settle onto the floor band (y ~ -0.45, px.y ~ 140..195)
    //    without grazing-angle upward pop (upper region px.y < 100 stays dark) or sinking below floor.
    {
      h.vfxHost.clearInstances();
      const auto ph = h.vfxHost.registerProgram(makeFallingGpuProg(VfxDepthCollisionMode::Bounce, 1.5f, 0.20f, 0.30f));
      REQUIRE(ph.has_value());
      REQUIRE(h.vfxHost.playOneShot(*ph, {.position = {0.0f, -0.10f, 0.0f}, .normal = {0.0f, -1.0f, 0.0f}, .scale = 1.0f},
                                    302U, true)
                  .has_value());
      PixelBuffer settled;
      for (int t = 0; t <= 32; ++t) {
        h.vfxHost.stepExactTicks(1U);
        settled = h.renderFrame(path, floorOnly);
      }
      const std::uint32_t pxFloorBand = countRegionIlluminated(settled, 64U, 130U, 192U, 200U, 120U);
      const std::uint32_t pxHighPop = countRegionIlluminated(settled, 64U, 20U, 192U, 100U, 120U);
      INFO("Depth rest settle floorBand=" << pxFloorBand << " highPop=" << pxHighPop);
      CHECK(pxFloorBand > 100U);
      CHECK(pxHighPop < 10U);
      REQUIRE(h.vfxHost.releaseProgram(*ph));
    }

    // 3. Foreground-occluder guard: Kill-mode GPU stream starting behind a 3.2 m-closer occluder (z = +2.2)
    //    at (-0.85, 0.25, -1.0) moving +X must NOT be falsely killed by the occluder and must emerge visibly on the right!
    {
      h.vfxHost.clearInstances();
      VfxProgram streamProg = makeFallingGpuProg(VfxDepthCollisionMode::Kill, 4.0f, 0.0f, 0.35f, 0.32f);
      streamProg.id = "gpu_occluder_stream";
      streamProg.emitters[0].gravity = {0.0f, 0.0f, 0.0f};
      streamProg.emitters[0].coneAngleRadians = 0.02f;
      streamProg.emitters[0].baseColorRgba = {0.10f, 0.90f, 1.0f, 1.0f};
      REQUIRE(validateVfxProgram(streamProg).isOk());

      const auto ph = h.vfxHost.registerProgram(std::move(streamProg));
      REQUIRE(ph.has_value());
      REQUIRE(h.vfxHost.playOneShot(*ph, {.position = {-0.85f, 0.25f, -1.0f}, .normal = {1.0f, 0.0f, 0.0f}, .scale = 1.0f},
                                    303U, true)
                  .has_value());
      PixelBuffer occludedEarly;
      PixelBuffer emergedLate;
      for (int t = 0; t <= 22; ++t) {
        h.vfxHost.stepExactTicks(1U);
        PixelBuffer f = h.renderFrame(path, occluderOnly);
        if (t == 4) occludedEarly = std::move(f);
        if (t == 22) emergedLate = std::move(f);
      }
      // At tick 4, stream is still behind the left foreground occluder (x ~ -0.58) -> hidden by depth test.
      // At tick 22, stream has crossed to x ~ +0.62 in the right half -> must emerge brightly illuminated!
      const std::uint32_t pxEarlyLeft = countRegionIlluminated(occludedEarly, 20U, 80U, 120U, 175U, 120U);
      const std::uint32_t pxEmergedRight = countRegionIlluminated(emergedLate, 132U, 80U, 236U, 175U, 120U);
      INFO("Foreground occluder guard earlyLeft=" << pxEarlyLeft << " emergedRight=" << pxEmergedRight);
      CHECK(pxEarlyLeft < 15U);
      CHECK(pxEmergedRight > 100U);
      REQUIRE(h.vfxHost.releaseProgram(*ph));
    }
  }

  h.shutdown();
}
