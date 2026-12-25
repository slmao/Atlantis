// Spec 0278 R2 / ADR 0315 D3: Real Vulkan GPU verification of instanced VFX particles under Fatal VVL.
// Covers:
//   - R03: single particle (instanceCount == 1), additive-only with zero transparent meshes, empty zero-draw identity
//   - R03: exact back-to-front transparent merging (far red smoke -> semi-transparent blue glass -> near green smoke)
//   - R04: Forward AND Deferred (DeferredBlend continuation with zero transparent meshes!) parity
//   - Stretched billboard sparks + flipbook UV rect + procedural shapes (SoftRadialGlow, SparkStreak, SoftSmokePuff)

#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/renderer/vfx_particles.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/compute_pipeline.h>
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
using atlantis::renderer::VfxAdditiveBatch;
using atlantis::renderer::VfxBlendParticleRef;
using atlantis::renderer::VfxParticleInstance;
using atlantis::renderer::VfxParticlePushConstants;
using atlantis::renderer::VfxRenderInput;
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
using atlantis::rhi::HdrFormat;
using atlantis::rhi::IndexType;
using atlantis::rhi::Pipeline;
using atlantis::rhi::ResourceState;
using atlantis::rhi::SampledTexture;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::Sampler;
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
  return {
      .view = {s[0], u[0], -f[0], 0.0f, s[1], u[1], -f[1], 0.0f, s[2], u[2], -f[2], 0.0f,
               -dot(s, eye), -dot(u, eye), dot(f, eye), 1.0f},
      .world = {s[0], s[1], s[2], 0.0f, u[0], u[1], u[2], 0.0f, -f[0], -f[1], -f[2], 0.0f,
                eye[0], eye[1], eye[2], 1.0f},
      .position = eye,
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

[[nodiscard]] Mesh createVerticalQuadMesh(Device& device, float minX, float maxX, float minY, float maxY, float z) {
  const std::array<PbrVertex, 4> verts{{
      {{minX, minY, z}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{maxX, minY, z}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{maxX, maxY, z}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{minX, maxY, z}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> indices{0, 1, 2, 0, 2, 3};
  return makeMesh(device, verts, indices, {minX, minY, z}, {maxX, maxY, z});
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

struct CameraEnvOverrides {
  std::uint32_t directionalLightCount = 1U;
  std::array<float, 3> sunDirection{0.25f, -0.92f, -0.30f};
  std::array<float, 3> sunColor{1.0f, 0.98f, 0.95f};
  float sunIntensity = 2.4f;
  std::uint32_t pointLightCount = 0U;
  std::array<float, 3> pointLightPos{0.0f, 0.0f, 0.0f};
  float pointLightRange = 0.0f;
  std::array<float, 3> pointLightColor{0.0f, 0.0f, 0.0f};
  float pointLightIntensity = 0.0f;
  std::array<float, 3> shL0{0.0f, 0.0f, 0.0f};
  std::array<float, 3> fogColor{0.0f, 0.0f, 0.0f};
  float fogDensity = 0.0f;
  float fogHeight = 0.0f;
  float fogHeightFalloff = 0.0f;
  float fogMaxOpacity = 1.0f;
};

void writeCameraAndLightUniform(Buffer& cameraBuf, Buffer& shadowLightBuf, const CameraRig& cam,
                                const std::array<float, 16>& proj, const std::array<float, 16>& lightView,
                                const std::array<float, 16>& lightProj, const CameraEnvOverrides& env = {}) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  std::memcpy(dst + 0, cam.view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  std::memcpy(dst + 128, &env.directionalLightCount, 4);
  std::memcpy(dst + 132, &env.pointLightCount, 4);
  const std::array<float, 8> dirLight{env.sunDirection[0], env.sunDirection[1], env.sunDirection[2], 0.0f,
                                      env.sunColor[0],     env.sunColor[1],     env.sunColor[2],     env.sunIntensity};
  std::memcpy(dst + 144, dirLight.data(), sizeof(dirLight));
  if (env.pointLightCount > 0U) {
    const std::array<float, 8> ptLight{env.pointLightPos[0],   env.pointLightPos[1],   env.pointLightPos[2],
                                       env.pointLightRange,    env.pointLightColor[0], env.pointLightColor[1],
                                       env.pointLightColor[2], env.pointLightIntensity};
    std::memcpy(dst + 176, ptLight.data(), sizeof(ptLight));
  }
  std::memcpy(dst + 2224, cam.position.data(), sizeof(cam.position));
  const std::array<float, 4> sh0{env.shL0[0], env.shL0[1], env.shL0[2], 0.0f};
  std::memcpy(dst + 2240, sh0.data(), sizeof(sh0));
  std::memcpy(dst + 2384, lightView.data(), 64);
  std::memcpy(dst + 2448, lightProj.data(), 64);
  const std::array<float, 8> fogBlock{env.fogColor[0], env.fogColor[1],     env.fogColor[2],   env.fogDensity,
                                      env.fogHeight,   env.fogHeightFalloff, env.fogMaxOpacity, 0.0f};
  std::memcpy(dst + 2512, fogBlock.data(), sizeof(fogBlock));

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

[[nodiscard]] float distSq(std::array<float, 3> a, std::array<float, 3> b) {
  const float dx = a[0] - b[0];
  const float dy = a[1] - b[1];
  const float dz = a[2] - b[2];
  return dx * dx + dy * dy + dz * dz;
}

struct VfxGpuFixture {
  std::unique_ptr<Device> device;
  std::optional<SceneRenderPipeline> pipeline;
  SceneRenderView view;
  std::unique_ptr<atlantis::rhi::OffscreenTarget> offscreen;
  std::unique_ptr<Buffer> cameraBuf;
  std::unique_ptr<Sampler> matSampler;
  std::unique_ptr<Sampler> linearClampSampler;
  std::unique_ptr<SampledTexture> darkGreyTex;
  std::unique_ptr<SampledTexture> flatNormalTex;
  std::unique_ptr<SampledTexture> whiteTex;
  std::unique_ptr<Material> opaqueMat;
  std::unique_ptr<Material> blueGlassMat;

  // VFX GPU resources
  std::unique_ptr<Pipeline> vfxBlendPipeline;
  std::unique_ptr<Pipeline> vfxAdditivePipeline;
  std::unique_ptr<Pipeline> vfxSoftBlendPipeline;
  std::unique_ptr<Pipeline> vfxSoftAdditivePipeline;
  std::unique_ptr<Pipeline> vfxRibbonBlendPipeline;
  std::unique_ptr<Pipeline> vfxRibbonAdditivePipeline;
  std::unique_ptr<Pipeline> vfxRibbonSoftBlendPipeline;
  std::unique_ptr<Pipeline> vfxMeshBlendPipeline;
  std::unique_ptr<Pipeline> vfxMeshAdditivePipeline;
  std::unique_ptr<Pipeline> vfxSoftCopyPipeline;
  std::unique_ptr<atlantis::rhi::HdrColorTarget> vfxSoftHdrTarget;
  std::unique_ptr<atlantis::rhi::ComputePipeline> vfxGpuSimPipeline;
  std::unique_ptr<Pipeline> vfxGpuBlendPipeline;
  std::unique_ptr<Pipeline> vfxGpuAdditivePipeline;
  std::unique_ptr<Pipeline> vfxGpuCopyPipeline;
  std::unique_ptr<atlantis::rhi::HdrColorTarget> vfxGpuHdrTarget;
  std::unique_ptr<Buffer> vfxGpuParamsBuf;
  std::unique_ptr<Buffer> vfxGpuStateBuf;
  std::unique_ptr<Buffer> vfxGpuInstancesBuf;
  std::unique_ptr<Buffer> vfxGpuIndirectBuf;
  std::unique_ptr<Buffer> vfxGpuIndirectInitBuf;
  std::unique_ptr<Sampler> nearestClampSampler;
  std::unique_ptr<Buffer> quadVb;
  std::unique_ptr<Buffer> quadIb;
  std::unique_ptr<Buffer> instanceVb;
  std::unique_ptr<Buffer> ribbonVb;
  std::unique_ptr<Buffer> ribbonIb;
  std::unique_ptr<Buffer> meshCubeVb;
  std::unique_ptr<Buffer> meshCubeIb;
  std::unique_ptr<Buffer> meshInstVb;
  std::uint32_t meshCubeIndexCount = 0U;

  static constexpr Extent2D kExtent{128, 128};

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
    linearClampSampler = [&] {
      auto r = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
    nearestClampSampler = [&] {
      auto r = device->createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();

    const std::array<std::uint8_t, 4> darkPx{40, 42, 46, 255};
    const std::array<std::uint8_t, 4> normalPx{128, 128, 255, 255};
    const std::array<std::uint8_t, 4> whitePx{255, 255, 255, 255};
    darkGreyTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, darkPx);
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
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 4,
    });
    REQUIRE(opaquePipe.isOk());
    opaqueMat = std::make_unique<Material>(
        std::move(opaquePipe.value()), MaterialPushConstantLayout::PbrDirectLit, darkGreyTex.get(), matSampler.get(),
        std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.9f, MaterialEnvironmentBinding::None,
        flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());

    auto glassPipe = device->createPipeline({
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
    REQUIRE(glassPipe.isOk());
    // High-alpha vivid blue glass so ordering between far red smoke, blue glass, and near green smoke is unmistakable.
    blueGlassMat = std::make_unique<Material>(
        std::move(glassPipe.value()), MaterialPushConstantLayout::PbrDirectLit, whiteTex.get(), matSampler.get(),
        std::array<float, 4>{0.02f, 0.12f, 0.95f, 0.85f}, 0.0f, 0.2f, MaterialEnvironmentBinding::None,
        flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0.05f, 0.25f, 2.2f}, MaterialAlphaMode::Blend, 0.0f, whiteTex.get());

    const auto vfxVert = readSpirv(*manifest.resolveVertexSpirv("vfx_particle"));
    const auto vfxFrag = readSpirv(*manifest.resolveFragmentSpirv("vfx_particle"));
    const auto makeVfxPipe = [&](ColorBlendMode blend) {
      auto r = device->createPipeline({
          .vertexShader = {vfxVert.data(), vfxVert.size()},
          .fragmentShader = {vfxFrag.data(), vfxFrag.size()},
          .vertexInputLayout = atlantis::renderer::vfxParticleVertexInputLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .depthFormat = DepthFormat::D32Sfloat,
          .pushConstantSizeBytes = sizeof(VfxParticlePushConstants),
          .sampledTextureBindingCount = 1,
          .hasCameraUniformBinding = true,
          .hasDepthAttachment = true,
          .depthWriteEnabled = false,
          .depthTestEnabled = true,
          .colorBlendMode = blend,
          .cullMode = CullMode::None,
      });
      REQUIRE(r.isOk());
      return std::move(r.value());
    };
    vfxBlendPipeline = makeVfxPipe(ColorBlendMode::PremultipliedAlpha);
    vfxAdditivePipeline = makeVfxPipe(ColorBlendMode::Additive);

    const auto vfxSoftVert = readSpirv(*manifest.resolveVertexSpirv("vfx_particle_soft"));
    const auto vfxSoftFrag = readSpirv(*manifest.resolveFragmentSpirv("vfx_particle_soft"));
    const auto makeSoftPipe = [&](ColorBlendMode blend) {
      auto r = device->createPipeline({
          .vertexShader = {vfxSoftVert.data(), vfxSoftVert.size()},
          .fragmentShader = {vfxSoftFrag.data(), vfxSoftFrag.size()},
          .vertexInputLayout = atlantis::renderer::vfxParticleVertexInputLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .pushConstantSizeBytes = sizeof(VfxParticlePushConstants),
          .sampledTextureBindingCount = 2,
          .hasCameraUniformBinding = true,
          .hasDepthAttachment = false,
          .depthWriteEnabled = false,
          .depthTestEnabled = false,
          .colorBlendMode = blend,
          .cullMode = CullMode::None,
      });
      REQUIRE(r.isOk());
      return std::move(r.value());
    };
    vfxSoftBlendPipeline = makeSoftPipe(ColorBlendMode::PremultipliedAlpha);
    vfxSoftAdditivePipeline = makeSoftPipe(ColorBlendMode::Additive);

    const auto ribVert = readSpirv(*manifest.resolveVertexSpirv("vfx_ribbon"));
    const auto ribFrag = readSpirv(*manifest.resolveFragmentSpirv("vfx_ribbon"));
    const auto makeRibPipe = [&](ColorBlendMode blend) {
      auto r = device->createPipeline({
          .vertexShader = {ribVert.data(), ribVert.size()},
          .fragmentShader = {ribFrag.data(), ribFrag.size()},
          .vertexInputLayout = atlantis::renderer::vfxRibbonVertexInputLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .depthFormat = DepthFormat::D32Sfloat,
          .pushConstantSizeBytes = sizeof(atlantis::renderer::VfxRibbonPushConstants),
          .sampledTextureBindingCount = 1,
          .hasCameraUniformBinding = true,
          .hasDepthAttachment = true,
          .depthWriteEnabled = false,
          .depthTestEnabled = true,
          .colorBlendMode = blend,
          .cullMode = CullMode::None,
      });
      REQUIRE(r.isOk());
      return std::move(r.value());
    };
    vfxRibbonBlendPipeline = makeRibPipe(ColorBlendMode::PremultipliedAlpha);
    vfxRibbonAdditivePipeline = makeRibPipe(ColorBlendMode::Additive);

    const auto ribSoftVert = readSpirv(*manifest.resolveVertexSpirv("vfx_ribbon_soft"));
    const auto ribSoftFrag = readSpirv(*manifest.resolveFragmentSpirv("vfx_ribbon_soft"));
    {
      auto r = device->createPipeline({
          .vertexShader = {ribSoftVert.data(), ribSoftVert.size()},
          .fragmentShader = {ribSoftFrag.data(), ribSoftFrag.size()},
          .vertexInputLayout = atlantis::renderer::vfxRibbonVertexInputLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .pushConstantSizeBytes = sizeof(atlantis::renderer::VfxRibbonPushConstants),
          .sampledTextureBindingCount = 2,
          .hasCameraUniformBinding = true,
          .hasDepthAttachment = false,
          .depthWriteEnabled = false,
          .depthTestEnabled = false,
          .colorBlendMode = ColorBlendMode::PremultipliedAlpha,
          .cullMode = CullMode::None,
      });
      REQUIRE(r.isOk());
      vfxRibbonSoftBlendPipeline = std::move(r.value());
    }

    const auto copyVert = readSpirv(*manifest.resolveVertexSpirv("temporal_antialiasing/composite"));
    const auto copyFrag = readSpirv(*manifest.resolveFragmentSpirv("temporal_antialiasing/composite"));
    {
      const std::array<atlantis::rhi::SpecializationConstant, 1> exactSpec{
          atlantis::rhi::SpecializationConstant{.constantId = 0U, .value = 1U}};
      auto r = device->createPipeline({
          .vertexShader = {copyVert.data(), copyVert.size()},
          .fragmentShader = {copyFrag.data(), copyFrag.size()},
          .vertexInputLayout = fullscreenLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .pushConstantSizeBytes = 0U,
          .sampledTextureBindingCount = 1U,
          .hasCameraUniformBinding = false,
          .hasDepthAttachment = false,
          .depthWriteEnabled = false,
          .depthTestEnabled = false,
          .fragmentSpecializationConstants = exactSpec,
      });
      REQUIRE(r.isOk());
      vfxSoftCopyPipeline = std::move(r.value());
    }
    {
      auto tgt = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
      REQUIRE(tgt.isOk());
      vfxSoftHdrTarget = std::move(tgt.value());
    }
    ribbonVb = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Vertex,
                                     .sizeBytes = sizeof(atlantis::renderer::VfxRibbonVertex) * 64U});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();
    ribbonIb = [&] {
      auto r = device->createBuffer(
          {.purpose = BufferPurpose::Index, .sizeBytes = sizeof(std::uint32_t) * 192U, .indexType = IndexType::Uint32});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();

    const auto verts = atlantis::renderer::vfxQuadVertices();
    const auto indices = atlantis::renderer::vfxQuadIndices();
    quadVb = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
      REQUIRE(r.isOk());
      std::memcpy(r.value()->mappedData(), verts.data(), sizeof(verts));
      return std::move(r.value());
    }();
    quadIb = [&] {
      auto r = device->createBuffer(
          {.purpose = BufferPurpose::Index, .sizeBytes = sizeof(indices), .indexType = IndexType::Uint16});
      REQUIRE(r.isOk());
      std::memcpy(r.value()->mappedData(), indices.data(), sizeof(indices));
      return std::move(r.value());
    }();
    instanceVb = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(VfxParticleInstance) * 64U});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();

    // Spec 0290 R2: vfx_mesh pipelines and unit cube geometry for GPU Mesh particle verification.
    const auto meshVert = readSpirv(*manifest.resolveVertexSpirv("vfx_mesh"));
    const auto meshFrag = readSpirv(*manifest.resolveFragmentSpirv("vfx_mesh"));
    const auto makeMeshPipe = [&](ColorBlendMode blend) {
      auto r = device->createPipeline({
          .vertexShader = {meshVert.data(), meshVert.size()},
          .fragmentShader = {meshFrag.data(), meshFrag.size()},
          .vertexInputLayout = atlantis::renderer::vfxMeshVertexInputLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .depthFormat = DepthFormat::D32Sfloat,
          .pushConstantSizeBytes = sizeof(atlantis::renderer::VfxMeshPushConstants),
          .sampledTextureBindingCount = 1,
          .hasCameraUniformBinding = true,
          .hasDepthAttachment = true,
          .depthWriteEnabled = false,
          .depthTestEnabled = true,
          .colorBlendMode = blend,
          .cullMode = CullMode::Back,
      });
      REQUIRE(r.isOk());
      return std::move(r.value());
    };
    vfxMeshBlendPipeline = makeMeshPipe(ColorBlendMode::PremultipliedAlpha);
    vfxMeshAdditivePipeline = makeMeshPipe(ColorBlendMode::Additive);

    using atlantis::renderer::VfxMeshVertex;
    const std::array<VfxMeshVertex, 24> cubeVerts{{
        {{-0.5f, -0.5f, 0.5f}, {0, 0, 1}, {0, 1}}, {{0.5f, -0.5f, 0.5f}, {0, 0, 1}, {1, 1}},
        {{0.5f, 0.5f, 0.5f}, {0, 0, 1}, {1, 0}},   {{-0.5f, 0.5f, 0.5f}, {0, 0, 1}, {0, 0}},
        {{0.5f, -0.5f, -0.5f}, {0, 0, -1}, {0, 1}}, {{-0.5f, -0.5f, -0.5f}, {0, 0, -1}, {1, 1}},
        {{-0.5f, 0.5f, -0.5f}, {0, 0, -1}, {1, 0}}, {{0.5f, 0.5f, -0.5f}, {0, 0, -1}, {0, 0}},
        {{0.5f, -0.5f, 0.5f}, {1, 0, 0}, {0, 1}},   {{0.5f, -0.5f, -0.5f}, {1, 0, 0}, {1, 1}},
        {{0.5f, 0.5f, -0.5f}, {1, 0, 0}, {1, 0}},   {{0.5f, 0.5f, 0.5f}, {1, 0, 0}, {0, 0}},
        {{-0.5f, -0.5f, -0.5f}, {-1, 0, 0}, {0, 1}}, {{-0.5f, -0.5f, 0.5f}, {-1, 0, 0}, {1, 1}},
        {{-0.5f, 0.5f, 0.5f}, {-1, 0, 0}, {1, 0}},   {{-0.5f, 0.5f, -0.5f}, {-1, 0, 0}, {0, 0}},
        {{-0.5f, 0.5f, 0.5f}, {0, 1, 0}, {0, 1}},   {{0.5f, 0.5f, 0.5f}, {0, 1, 0}, {1, 1}},
        {{0.5f, 0.5f, -0.5f}, {0, 1, 0}, {1, 0}},   {{-0.5f, 0.5f, -0.5f}, {0, 1, 0}, {0, 0}},
        {{-0.5f, -0.5f, -0.5f}, {0, -1, 0}, {0, 1}}, {{0.5f, -0.5f, -0.5f}, {0, -1, 0}, {1, 1}},
        {{0.5f, -0.5f, 0.5f}, {0, -1, 0}, {1, 0}},   {{-0.5f, -0.5f, 0.5f}, {0, -1, 0}, {0, 0}},
    }};
    std::array<std::uint16_t, 36> cubeIdx{};
    for (std::uint16_t f = 0; f < 6; ++f) {
      const std::uint16_t b = static_cast<std::uint16_t>(f * 4U);
      cubeIdx[f * 6U + 0U] = b;
      cubeIdx[f * 6U + 1U] = static_cast<std::uint16_t>(b + 1U);
      cubeIdx[f * 6U + 2U] = static_cast<std::uint16_t>(b + 2U);
      cubeIdx[f * 6U + 3U] = b;
      cubeIdx[f * 6U + 4U] = static_cast<std::uint16_t>(b + 2U);
      cubeIdx[f * 6U + 5U] = static_cast<std::uint16_t>(b + 3U);
    }
    meshCubeIndexCount = 36U;
    meshCubeVb = [&] {
      auto r = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(cubeVerts)});
      REQUIRE(r.isOk());
      std::memcpy(r.value()->mappedData(), cubeVerts.data(), sizeof(cubeVerts));
      return std::move(r.value());
    }();
    meshCubeIb = [&] {
      auto r = device->createBuffer(
          {.purpose = BufferPurpose::Index, .sizeBytes = sizeof(cubeIdx), .indexType = IndexType::Uint16});
      REQUIRE(r.isOk());
      std::memcpy(r.value()->mappedData(), cubeIdx.data(), sizeof(cubeIdx));
      return std::move(r.value());
    }();
    meshInstVb = [&] {
      auto r = device->createBuffer(
          {.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(atlantis::renderer::VfxMeshInstance) * 32U});
      REQUIRE(r.isOk());
      return std::move(r.value());
    }();

    // Spec 0291 R4 / Spec 0292 R2: RenderGraph-native GPU Compute particle simulation + alive-list compaction + indirect draw.
    if (const auto simPath = manifest.resolveComputeSpirv("vfx/gpu_sim"); simPath.has_value()) {
      const auto simSpv = readSpirv(*simPath);
      const std::array<atlantis::rhi::ComputeBindingDesc, 6> simBindings{
          atlantis::rhi::ComputeBindingDesc{.binding = 0U, .type = atlantis::rhi::ComputeDescriptorType::UniformBuffer},
          atlantis::rhi::ComputeBindingDesc{.binding = 1U, .type = atlantis::rhi::ComputeDescriptorType::SampledTexture},
          atlantis::rhi::ComputeBindingDesc{.binding = 2U, .type = atlantis::rhi::ComputeDescriptorType::StorageBuffer},
          atlantis::rhi::ComputeBindingDesc{.binding = 3U, .type = atlantis::rhi::ComputeDescriptorType::StorageBuffer},
          atlantis::rhi::ComputeBindingDesc{.binding = 4U, .type = atlantis::rhi::ComputeDescriptorType::StorageBuffer},
          atlantis::rhi::ComputeBindingDesc{.binding = 5U, .type = atlantis::rhi::ComputeDescriptorType::StorageBuffer},
      };
      auto simPipe = device->createComputePipeline({
          .computeShader = {simSpv.data(), simSpv.size()},
          .bindings = simBindings,
          .pushConstantSizeBytes = sizeof(atlantis::renderer::VfxGpuSimPushConstants),
      });
      REQUIRE(simPipe.isOk());
      vfxGpuSimPipeline = std::move(simPipe.value());

      const auto gpuVert = readSpirv(*manifest.resolveVertexSpirv("vfx_gpu_particle"));
      const auto gpuFrag = readSpirv(*manifest.resolveFragmentSpirv("vfx_gpu_particle"));
      const auto makeGpuDrawPipe = [&](ColorBlendMode blend) {
        auto r = device->createPipeline({
            .vertexShader = {gpuVert.data(), gpuVert.size()},
            .fragmentShader = {gpuFrag.data(), gpuFrag.size()},
            .vertexInputLayout = atlantis::renderer::vfxGpuParticleVertexInputLayout(),
            .colorFormat = HdrFormat::Rgba16Float,
            .depthFormat = DepthFormat::D32Sfloat,
            .pushConstantSizeBytes = sizeof(VfxParticlePushConstants),
            .sampledTextureBindingCount = 1U,
            .hasCameraUniformBinding = true,
            .hasDepthAttachment = true,
            .depthWriteEnabled = false,
            .depthTestEnabled = true,
            .colorBlendMode = blend,
            .cullMode = CullMode::None,
            .hasVertexStorageBuffer = true,
        });
        REQUIRE(r.isOk());
        return std::move(r.value());
      };
      vfxGpuBlendPipeline = makeGpuDrawPipe(ColorBlendMode::PremultipliedAlpha);
      vfxGpuAdditivePipeline = makeGpuDrawPipe(ColorBlendMode::Additive);

      const std::array<atlantis::rhi::SpecializationConstant, 1> exactSpec{
          atlantis::rhi::SpecializationConstant{.constantId = 0U, .value = 1U}};
      auto gpuCopyRes = device->createPipeline({
          .vertexShader = {copyVert.data(), copyVert.size()},
          .fragmentShader = {copyFrag.data(), copyFrag.size()},
          .vertexInputLayout = fullscreenLayout(),
          .colorFormat = HdrFormat::Rgba16Float,
          .depthFormat = DepthFormat::D32Sfloat,
          .pushConstantSizeBytes = 0U,
          .sampledTextureBindingCount = 1U,
          .hasCameraUniformBinding = false,
          .hasDepthAttachment = true,
          .depthWriteEnabled = false,
          .depthTestEnabled = false,
          .fragmentSpecializationConstants = exactSpec,
      });
      REQUIRE(gpuCopyRes.isOk());
      vfxGpuCopyPipeline = std::move(gpuCopyRes.value());

      auto gpuHdrRes = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
      REQUIRE(gpuHdrRes.isOk());
      vfxGpuHdrTarget = std::move(gpuHdrRes.value());

      auto paramsRes = device->createBuffer({
          .purpose = BufferPurpose::Storage,
          .sizeBytes = sizeof(atlantis::renderer::VfxGpuEmitterParams) * 4U,
      });
      REQUIRE(paramsRes.isOk());
      vfxGpuParamsBuf = std::move(paramsRes.value());

      auto stateRes = device->createBuffer({
          .purpose = BufferPurpose::StorageReadWrite,
          .sizeBytes = sizeof(atlantis::renderer::VfxGpuParticleState) * 2048U,
          .memoryUsage = atlantis::rhi::BufferMemoryUsage::DeviceLocal,
      });
      REQUIRE(stateRes.isOk());
      vfxGpuStateBuf = std::move(stateRes.value());

      auto instRes = device->createBuffer({
          .purpose = BufferPurpose::StorageReadWrite,
          .sizeBytes = sizeof(VfxParticleInstance) * 2048U,
          .memoryUsage = atlantis::rhi::BufferMemoryUsage::DeviceLocal,
      });
      REQUIRE(instRes.isOk());
      vfxGpuInstancesBuf = std::move(instRes.value());

      auto indRes = device->createBuffer({
          .purpose = BufferPurpose::IndirectStorage,
          .sizeBytes = sizeof(atlantis::renderer::VfxDrawIndexedIndirectCommand) * 4U,
          .memoryUsage = atlantis::rhi::BufferMemoryUsage::DeviceLocal,
      });
      REQUIRE(indRes.isOk());
      vfxGpuIndirectBuf = std::move(indRes.value());

      auto indInitRes = device->createBuffer({
          .purpose = BufferPurpose::Staging,
          .sizeBytes = sizeof(atlantis::renderer::VfxDrawIndexedIndirectCommand) * 4U,
      });
      REQUIRE(indInitRes.isOk());
      std::array<atlantis::renderer::VfxDrawIndexedIndirectCommand, 4U> initCmds{};
      for (auto& cmd : initCmds) {
        cmd = {.indexCount = 6U, .instanceCount = 0U, .firstIndex = 0U, .vertexOffset = 0, .firstInstance = 0U};
      }
      std::memcpy(indInitRes.value()->mappedData(), initCmds.data(), sizeof(initCmds));
      vfxGpuIndirectInitBuf = std::move(indInitRes.value());
    }
  }

  [[nodiscard]] atlantis::renderer::VfxDrawIndexedIndirectCommand readbackIndirectCommand(std::uint32_t emitterIdx) {
    REQUIRE(vfxGpuIndirectBuf != nullptr);
    const std::size_t totalBytes = sizeof(atlantis::renderer::VfxDrawIndexedIndirectCommand) * 4U;
    auto rb = device->createBuffer({.purpose = BufferPurpose::Readback, .sizeBytes = totalBytes});
    REQUIRE(rb.isOk());
    auto target = offscreen->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    atlantis::render_graph::RenderGraphBuilder builder;
    const auto res = builder.declareResource("vfx_ind_rb");
    const auto pass = builder.declarePass("vfx_ind_copy");
    builder.reads(pass, res, ResourceState::TransferSource);
    builder.setExecute(pass, [&](atlantis::rhi::CommandList& c) {
      c.copyBuffer(*vfxGpuIndirectBuf, *rb.value(), totalBytes);
    });
    const auto compiled = builder.compile();
    REQUIRE(compiled.isOk());
    atlantis::render_graph::execute(compiled.value(),
                                    {{.resource = compiled.value().resourceAt(0),
                                      .incomingState = ResourceState::IndirectArgumentRead,
                                      .finalState = ResourceState::IndirectArgumentRead,
                                      .buffer = vfxGpuIndirectBuf.get()}},
                                    *cmd.value());
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    atlantis::renderer::VfxDrawIndexedIndirectCommand out{};
    std::memcpy(&out,
                static_cast<const std::uint8_t*>(rb.value()->mappedData()) +
                    emitterIdx * sizeof(atlantis::renderer::VfxDrawIndexedIndirectCommand),
                sizeof(out));
    return out;
  }

  struct RenderResult {
    std::vector<std::uint8_t> rgba;
    std::uint32_t mainPassDrawCalls = 0;
  };

  RenderResult render(RenderPath path, const CameraRig& cam, const std::array<float, 16>& proj,
                      std::vector<DrawItem> items, std::span<const VfxParticleInstance> instances,
                      std::span<const VfxBlendParticleRef> blendRefs,
                      std::span<const VfxAdditiveBatch> additiveBatches,
                      std::span<const VfxBlendParticleRef> softBlendRefs = {},
                      std::span<const atlantis::renderer::VfxRibbonVertex> ribVerts = {},
                      std::span<const std::uint32_t> ribIndices = {},
                      std::span<const atlantis::renderer::VfxRibbonBatch> hardAddRibbons = {},
                      std::span<const atlantis::renderer::VfxRibbonBatch> softBlendRibbons = {},
                      const CameraEnvOverrides& env = {},
                      std::span<const atlantis::renderer::VfxMeshInstance> meshInstances = {},
                      std::span<const atlantis::renderer::VfxMeshBatch> blendMeshBatches = {},
                      std::span<const atlantis::renderer::VfxMeshBatch> addMeshBatches = {},
                      std::span<const atlantis::renderer::VfxGpuComputeBatch> gpuBatches = {},
                      bool gpuStateInitialized = false,
                      std::span<const VfxAdditiveBatch> softAdditiveBatches = {}) {
    const auto lightView = makeLookAt({4.0f, 12.0f, 4.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}).view;
    const auto lightProj = makeOrtho(10.0f, 10.0f, 1.0f, 30.0f);
    writeCameraAndLightUniform(*cameraBuf, pipeline->shadowLightSpaceBuffer(), cam, proj, lightView, lightProj, env);

    if (!instances.empty()) {
      std::memcpy(instanceVb->mappedData(), instances.data(), instances.size_bytes());
    }
    if (!ribVerts.empty()) {
      std::memcpy(ribbonVb->mappedData(), ribVerts.data(), ribVerts.size_bytes());
    }
    if (!ribIndices.empty()) {
      std::memcpy(ribbonIb->mappedData(), ribIndices.data(), ribIndices.size_bytes());
    }
    if (!meshInstances.empty()) {
      std::memcpy(meshInstVb->mappedData(), meshInstances.data(), meshInstances.size_bytes());
    }

    const bool hasSoft = !softBlendRefs.empty() || !softBlendRibbons.empty() || !softAdditiveBatches.empty();
    const bool hasMeshes = !blendMeshBatches.empty() || !addMeshBatches.empty();
    const bool hasGpuCompute = !gpuBatches.empty() && vfxGpuSimPipeline != nullptr;
    const bool hasVfx = !blendRefs.empty() || !additiveBatches.empty() || !hardAddRibbons.empty() || hasSoft || hasMeshes || hasGpuCompute;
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
            .preserveSampleableDepth = hasSoft || hasGpuCompute,
            .hasVfxParticles = hasVfx,
        });
    if (path == RenderPath::Deferred) {
      REQUIRE(prepared.deferredActive);
    }

    std::optional<VfxRenderInput> vfxInput;
    if (hasVfx) {
      vfxInput.emplace(VfxRenderInput{
          .blendPipeline = *vfxBlendPipeline,
          .additivePipeline = *vfxAdditivePipeline,
          .defaultWhiteTexture = *whiteTex,
          .defaultSampler = *linearClampSampler,
          .quadVertexBuffer = *quadVb,
          .quadIndexBuffer = *quadIb,
          .instanceBuffer = *instanceVb,
          .blendParticles = blendRefs,
          .additiveBatches = additiveBatches,
          .ribbonVertexBuffer = !ribVerts.empty() ? ribbonVb.get() : nullptr,
          .ribbonIndexBuffer = !ribIndices.empty() ? ribbonIb.get() : nullptr,
          .additiveRibbonBatches = hardAddRibbons,
          .meshInstanceBuffer = hasMeshes ? meshInstVb.get() : nullptr,
          .blendMeshBatches = blendMeshBatches,
          .additiveMeshBatches = addMeshBatches,
          .softHdrTarget = hasSoft ? vfxSoftHdrTarget.get() : nullptr,
          .softCopyPipeline = hasSoft ? vfxSoftCopyPipeline.get() : nullptr,
          .depthSampler = (hasSoft || hasGpuCompute) ? nearestClampSampler.get() : nullptr,
          .softBlendPipeline = hasSoft ? vfxSoftBlendPipeline.get() : nullptr,
          .softAdditivePipeline = hasSoft ? vfxSoftAdditivePipeline.get() : nullptr,
          .softBlendParticles = softBlendRefs,
          .softAdditiveBatches = softAdditiveBatches,
          .softBlendRibbonBatches = softBlendRibbons,
          .gpuSimPipeline = hasGpuCompute ? vfxGpuSimPipeline.get() : nullptr,
          .gpuParamsBuffer = hasGpuCompute ? vfxGpuParamsBuf.get() : nullptr,
          .gpuStateBuffer = hasGpuCompute ? vfxGpuStateBuf.get() : nullptr,
          .gpuInstanceBuffer = hasGpuCompute ? vfxGpuInstancesBuf.get() : nullptr,
          .gpuIndirectBuffer = hasGpuCompute ? vfxGpuIndirectBuf.get() : nullptr,
          .gpuIndirectInitBuffer = hasGpuCompute ? vfxGpuIndirectInitBuf.get() : nullptr,
          .gpuIndirectResetBytes =
              hasGpuCompute ? gpuBatches.size() * sizeof(atlantis::renderer::VfxDrawIndexedIndirectCommand) : 0U,
          .gpuStateIncoming = gpuStateInitialized ? ResourceState::ComputeShaderWrite : ResourceState::Undefined,
          .gpuHdrTarget = hasGpuCompute ? vfxGpuHdrTarget.get() : nullptr,
          .gpuCopyPipeline = hasGpuCompute ? vfxGpuCopyPipeline.get() : nullptr,
          .gpuBlendPipeline = hasGpuCompute ? vfxGpuBlendPipeline.get() : nullptr,
          .gpuAdditivePipeline = hasGpuCompute ? vfxGpuAdditivePipeline.get() : nullptr,
          .gpuBatches = gpuBatches,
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
            .vfxParticles = vfxInput ? &*vfxInput : nullptr,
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

TEST_CASE("Spec 0278 R2 / Plan R03-R04: Single-instance VFX, additive-only with zero transparent meshes, Forward & Deferred parity, and Fatal VVL=0",
          "[vulkan_backend][gpu][vfx_particle]") {
  VfxGpuFixture fx;
  fx.init("Atlantis VFX Forward Deferred Parity GPU Test");

  // Opaque backdrop wall at Z = -5; ZERO transparent meshes in scene!
  Mesh backdrop = createVerticalQuadMesh(*fx.device, -6.0f, 6.0f, -6.0f, 6.0f, -5.0f);
  const std::vector<DrawItem> opaqueOnly{
      {.mesh = &backdrop, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};

  const CameraRig cam = makeLookAt({0.0f, 0.0f, 4.0f}, {0.0f, 0.0f, -5.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  // Single additive flash particle (instanceCount == 1) + 2 velocity-stretched spark streaks.
  std::array<VfxParticleInstance, 3> instances{};
  // [0]: single bright warm flash billboard at center (0, 0, 0)
  instances[0] = VfxParticleInstance{
      .centerWidth = {0.0f, 0.0f, 0.0f, 1.8f},
      .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 1.8f},
      .rgbAlpha = {3.2f, 2.0f, 0.5f, 1.0f},
      .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
  };
  // [1..2]: stretched sparks left/right
  instances[1] = VfxParticleInstance{
      .centerWidth = {-1.2f, 0.3f, 0.0f, 0.35f},
      .axisOrAngleHeight = {0.7f, 0.7f, 0.0f, 1.1f},
      .rgbAlpha = {3.5f, 1.5f, 0.2f, 1.0f},
      .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
  };
  instances[2] = VfxParticleInstance{
      .centerWidth = {1.2f, 0.3f, 0.0f, 0.35f},
      .axisOrAngleHeight = {-0.7f, 0.7f, 0.0f, 1.1f},
      .rgbAlpha = {3.5f, 1.5f, 0.2f, 1.0f},
      .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
  };

  const std::array<VfxAdditiveBatch, 1> singleAdditive{{
      {.firstInstance = 0U, .instanceCount = 1U, .renderMode = 0U, .proceduralShape = 1U},
  }};
  const std::array<VfxAdditiveBatch, 2> flashAndSparks{{
      {.firstInstance = 0U, .instanceCount = 1U, .renderMode = 0U, .proceduralShape = 1U},
      {.firstInstance = 1U, .instanceCount = 2U, .renderMode = 1U, .proceduralShape = 2U},
  }};

  std::array<std::uint8_t, 4> forwardCenter{};
  std::array<std::uint8_t, 4> deferredCenter{};

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto base = fx.render(path, cam, proj, opaqueOnly, {}, {}, {});
    const auto single = fx.render(path, cam, proj, opaqueOnly, instances, {}, singleAdditive);
    const auto multi = fx.render(path, cam, proj, opaqueOnly, instances, {}, flashAndSparks);

    // Empty VFX issues 0 extra draws; single additive adds 1; flash + 2-spark batch adds 2.
    CHECK(single.mainPassDrawCalls == base.mainPassDrawCalls + 1U);
    CHECK(multi.mainPassDrawCalls == base.mainPassDrawCalls + 2U);

    const auto basePx = samplePixel(base.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    const auto singlePx = samplePixel(single.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    CHECK(static_cast<int>(singlePx[0]) > static_cast<int>(basePx[0]) + 100);
    CHECK(static_cast<int>(singlePx[1]) > static_cast<int>(basePx[1]) + 80);

    if (path == RenderPath::Forward) {
      forwardCenter = singlePx;
    } else {
      deferredCenter = singlePx;
    }
  }

  // Forward and Deferred render paths agree closely on the lit particle center.
  CHECK(std::abs(static_cast<int>(forwardCenter[0]) - static_cast<int>(deferredCenter[0])) <= 12);
  CHECK(std::abs(static_cast<int>(forwardCenter[1]) - static_cast<int>(deferredCenter[1])) <= 12);

  fx.shutdown();
}

TEST_CASE("Spec 0278 R2 / Plan R03: Two-pointer transparent merging orders far smoke -> glass -> near smoke on Forward & Deferred",
          "[vulkan_backend][gpu][vfx_particle]") {
  VfxGpuFixture fx;
  fx.init("Atlantis VFX Glass Interleaving GPU Test");

  // Camera sits at Z = +6 looking -Z.
  // - Opaque dark backdrop wall at Z = -6
  // - Far red smoke particle at Z = -2 (behind glass -> attenuated and tinted blue by glass!)
  // - Semi-transparent blue glass wall at Z = 0
  // - Near green smoke particle at Z = +2 (in front of glass -> dominates over blue glass!)
  Mesh backdrop = createVerticalQuadMesh(*fx.device, -6.0f, 6.0f, -6.0f, 6.0f, -6.0f);
  Mesh glassWall = createVerticalQuadMesh(*fx.device, -4.0f, 4.0f, -4.0f, 4.0f, 0.0f);
  const std::vector<DrawItem> sceneItems{
      {.mesh = &backdrop, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()},
      {.mesh = &glassWall, .material = fx.blueGlassMat.get(), .objectToWorld = makeIdentity()},
  };

  const CameraRig cam = makeLookAt({0.0f, 0.0f, 6.0f}, {0.0f, 0.0f, -6.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  // Far red smoke on left (X = -1.2, Z = -2.0) and near green smoke on right (X = +1.2, Z = +2.0),
  // PLUS overlapping center pair (far red at (0, 0, -2) behind glass, near green at (0, 0, +2) in front of glass).
  // Wait: keep left/right cleanly separated so we test BOTH:
  //   Left side  (x=32, y=64): far red smoke behind blue glass -> blue channel dominates over red!
  //   Right side (x=96, y=64): near green smoke in front of blue glass -> green channel dominates over blue!
  std::array<VfxParticleInstance, 2> instances{};
  // Packed back-to-front: [0] is far red smoke (Z = -2), [1] is near green smoke (Z = +2).
  instances[0] = VfxParticleInstance{
      .centerWidth = {-1.0f, 0.0f, -2.0f, 3.2f},
      .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 3.2f},
      .rgbAlpha = {2.4f, 0.05f, 0.05f, 0.92f},
      .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
  };
  instances[1] = VfxParticleInstance{
      .centerWidth = {+1.0f, 0.0f, +2.0f, 2.4f},
      .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 2.4f},
      .rgbAlpha = {0.05f, 2.4f, 0.05f, 0.92f},
      .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
  };

  const std::array<VfxBlendParticleRef, 2> blendRefs{{
      {.sortDistanceSq = distSq(cam.position, {-1.0f, 0.0f, -2.0f}),
       .instanceIndex = 0U,
       .renderMode = 0U,
       .proceduralShape = 0U},  // Texture (solid white) so alpha = 0.92 is uniform across the quad
      {.sortDistanceSq = distSq(cam.position, {+1.0f, 0.0f, +2.0f}),
       .instanceIndex = 1U,
       .renderMode = 0U,
       .proceduralShape = 0U},
  }};

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto out = fx.render(path, cam, proj, sceneItems, instances, blendRefs, {});

    // Far red smoke (left, behind glass): drawn BEFORE blue glass -> glass covers it -> B > R!
    const auto farRedBehindGlass = samplePixel(out.rgba, VfxGpuFixture::kExtent, 44U, 64U);
    // Near green smoke (right, in front of glass): drawn AFTER blue glass -> covers glass -> G > B!
    const auto nearGreenInFrontOfGlass = samplePixel(out.rgba, VfxGpuFixture::kExtent, 96U, 64U);

    INFO("path=" << (path == RenderPath::Forward ? "Forward" : "Deferred")
                 << " farRedBehindGlass=(" << int(farRedBehindGlass[0]) << "," << int(farRedBehindGlass[1]) << ","
                 << int(farRedBehindGlass[2]) << ")"
                 << " nearGreenInFrontOfGlass=(" << int(nearGreenInFrontOfGlass[0]) << ","
                 << int(nearGreenInFrontOfGlass[1]) << "," << int(nearGreenInFrontOfGlass[2]) << ")");
    CHECK(static_cast<int>(farRedBehindGlass[2]) > static_cast<int>(farRedBehindGlass[0]) + 40);
    CHECK(static_cast<int>(nearGreenInFrontOfGlass[1]) > static_cast<int>(nearGreenInFrontOfGlass[2]) + 80);
  }

  fx.shutdown();
}

TEST_CASE("Spec 0285 R2-R4: Flipbook cross-fade, Depth Soft Particles wall fade & occlusion, and CPU Ribbon on Forward & Deferred (VVL=0)",
          "[vulkan_backend][gpu][vfx_particle]") {
  VfxGpuFixture fx;
  fx.init("Atlantis VFX F2 Soft Flipbook Ribbon GPU Test");

  // Opaque dark backdrop wall at Z = 0.0; camera at Z = +5.0 looking toward -Z.
  Mesh wall = createVerticalQuadMesh(*fx.device, -6.0f, 6.0f, -6.0f, 6.0f, 0.0f);
  const std::vector<DrawItem> sceneItems{
      {.mesh = &wall, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()},
  };
  const CameraRig cam = makeLookAt({0.0f, 0.0f, 5.0f}, {0.0f, 0.0f, -5.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  // 1-3: Run Flipbook 2x2 blending, Depth Soft Particles (wall fade & occlusion), and CPU Ribbon
  // (hard Additive & soft PremultipliedAlpha) on Forward first, then Deferred (single path transition).
  const std::array<std::uint8_t, 16> atlas2x2{
      255, 0,   0, 255,   0, 255,   0, 255,  // row 0: cell0 red, cell1 green
        0, 0, 255, 255, 255, 255, 255, 255,  // row 1: cell2 blue, cell3 white
  };
  auto atlasTex = uploadTexture(*fx.device, SampledTextureFormat::Rgba8Srgb, {2, 2}, atlas2x2);

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    // 1. Flipbook 2x2 frame blending: top-left (cell 0) = pure red, top-right (cell 1) = pure green.
    {
      const std::array<VfxParticleInstance, 1> hardCell0{{
          {.centerWidth = {0.0f, 0.0f, 1.5f, 3.0f},
           .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 3.0f},
           .rgbAlpha = {1.5f, 1.5f, 1.5f, 0.95f},
           .uvRect = {0.0f, 0.0f, 0.5f, 0.5f},
           .nextUvAndParams = {0.5f, 0.0f, 0.0f, 0.0f}},
      }};
      const std::array<VfxParticleInstance, 1> blendedHalf{{
          {.centerWidth = {0.0f, 0.0f, 1.5f, 3.0f},
           .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 3.0f},
           .rgbAlpha = {1.5f, 1.5f, 1.5f, 0.95f},
           .uvRect = {0.0f, 0.0f, 0.5f, 0.5f},
           .nextUvAndParams = {0.5f, 0.0f, 0.5f, 0.0f}},
      }};
      const std::array<VfxBlendParticleRef, 1> ref{{
          {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, 1.5f}),
           .instanceIndex = 0U,
           .renderMode = 0U,
           .proceduralShape = 0U,
           .texture = atlasTex.get(),
           .sampler = fx.nearestClampSampler.get()},
      }};
      const auto out0 = fx.render(path, cam, proj, sceneItems, hardCell0, ref, {});
      const auto outHalf = fx.render(path, cam, proj, sceneItems, blendedHalf, ref, {});
      const auto px0 = samplePixel(out0.rgba, VfxGpuFixture::kExtent, 64U, 64U);
      const auto pxHalf = samplePixel(outHalf.rgba, VfxGpuFixture::kExtent, 64U, 64U);
      CHECK(static_cast<int>(px0[0]) > static_cast<int>(px0[1]) + 100);       // pure red cell 0
      CHECK(static_cast<int>(pxHalf[0]) > 100);                               // blended yellow: strong red
      CHECK(static_cast<int>(pxHalf[1]) > 100);                               // blended yellow: strong green
      CHECK(std::abs(static_cast<int>(pxHalf[0]) - static_cast<int>(pxHalf[1])) < 45);
    }

    // 2. Depth Soft Particles on Forward & Deferred (wall at Z=0):
    //    - Particle at Z=+0.20 (0.20 m in front of wall) with softFadeMeters=2.0 fades smoothly vs hard-edge!
    //    - Particle at Z=-1.0 (behind wall) is 100% occluded (discard)!
    {
      const auto baseline = fx.render(path, cam, proj, sceneItems, {}, {}, {});
      const auto basePx = samplePixel(baseline.rgba, VfxGpuFixture::kExtent, 64U, 64U);

      const std::array<VfxParticleInstance, 1> hardNearWall{{
          {.centerWidth = {0.0f, 0.0f, 0.20f, 3.0f},
           .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 3.0f},
           .rgbAlpha = {2.5f, 2.5f, 2.5f, 0.95f},
           .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
           .nextUvAndParams = {0.0f, 0.0f, 0.0f, 0.0f}},
      }};
      const std::array<VfxBlendParticleRef, 1> hardRef{{
          {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, 0.20f}), .instanceIndex = 0U, .renderMode = 0U, .proceduralShape = 0U},
      }};
      const auto hardOut = fx.render(path, cam, proj, sceneItems, hardNearWall, hardRef, {});
      const auto hardPx = samplePixel(hardOut.rgba, VfxGpuFixture::kExtent, 64U, 64U);

      const std::array<VfxParticleInstance, 1> softNearWall{{
          {.centerWidth = {0.0f, 0.0f, 0.20f, 3.0f},
           .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 3.0f},
           .rgbAlpha = {2.5f, 2.5f, 2.5f, 0.95f},
           .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
           .nextUvAndParams = {0.0f, 0.0f, 0.0f, 2.0f}},
      }};
      const std::array<VfxBlendParticleRef, 1> softRef{{
          {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, 0.20f}), .instanceIndex = 0U, .renderMode = 0U, .proceduralShape = 0U},
      }};
      const auto softOut = fx.render(path, cam, proj, sceneItems, softNearWall, {}, {}, softRef);
      const auto softPx = samplePixel(softOut.rgba, VfxGpuFixture::kExtent, 64U, 64U);

      const std::array<VfxParticleInstance, 1> softBehindWall{{
          {.centerWidth = {0.0f, 0.0f, -1.0f, 4.0f},
           .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 4.0f},
           .rgbAlpha = {4.0f, 0.2f, 0.2f, 0.95f},
           .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
           .nextUvAndParams = {0.0f, 0.0f, 0.0f, 1.0f}},
      }};
      const std::array<VfxBlendParticleRef, 1> behindRef{{
          {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, -1.0f}), .instanceIndex = 0U, .renderMode = 0U, .proceduralShape = 0U},
      }};
      const auto behindOut = fx.render(path, cam, proj, sceneItems, softBehindWall, {}, {}, behindRef);
      const auto behindPx = samplePixel(behindOut.rgba, VfxGpuFixture::kExtent, 64U, 64U);

      INFO("path=" << (path == RenderPath::Forward ? "Forward" : "Deferred")
                   << " base=" << int(basePx[0]) << " soft=" << int(softPx[0])
                   << " hard=" << int(hardPx[0]) << " behind=" << int(behindPx[0]));
      CHECK(static_cast<int>(hardPx[0]) > static_cast<int>(softPx[0]) + 40);
      CHECK(static_cast<int>(softPx[0]) > static_cast<int>(basePx[0]) + 5);
      CHECK(std::abs(static_cast<int>(behindPx[0]) - static_cast<int>(basePx[0])) <= 2);
    }

    // 3. CPU Ribbon / Trail strip (hard Additive & soft PremultipliedAlpha) on Forward & Deferred (VVL=0).
    {
      using atlantis::renderer::VfxRibbonBatch;
      using atlantis::renderer::VfxRibbonVertex;
      const std::array<VfxRibbonVertex, 4> ribVerts{{
          {.positionSoftFade = {-2.0f, -0.45f, 1.5f, 0.4f}, .rgbAlpha = {0.2f, 2.2f, 3.0f, 0.95f}, .uvPad = {0.0f, 0.0f, 0.0f, 0.0f}},
          {.positionSoftFade = {-2.0f,  0.45f, 1.5f, 0.4f}, .rgbAlpha = {0.2f, 2.2f, 3.0f, 0.95f}, .uvPad = {0.0f, 1.0f, 0.0f, 0.0f}},
          {.positionSoftFade = {+2.0f, -0.45f, 1.5f, 0.4f}, .rgbAlpha = {0.2f, 2.2f, 3.0f, 0.95f}, .uvPad = {2.0f, 0.0f, 0.0f, 0.0f}},
          {.positionSoftFade = {+2.0f,  0.45f, 1.5f, 0.4f}, .rgbAlpha = {0.2f, 2.2f, 3.0f, 0.95f}, .uvPad = {2.0f, 1.0f, 0.0f, 0.0f}},
      }};
      const std::array<std::uint32_t, 6> ribIndices{0U, 1U, 2U, 2U, 1U, 3U};
      const std::array<VfxRibbonBatch, 1> addRib{{
          {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, 1.5f}),
           .firstIndex = 0U,
           .indexCount = 6U,
           .premultipliedAlpha = false,
           .pipeline = fx.vfxRibbonAdditivePipeline.get()},
      }};
      const std::array<VfxRibbonBatch, 1> softRib{{
          {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, 1.5f}),
           .firstIndex = 0U,
           .indexCount = 6U,
           .premultipliedAlpha = true,
           .pipeline = fx.vfxRibbonSoftBlendPipeline.get()},
      }};

      const auto addOut = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, ribVerts, ribIndices, addRib, {});
      const auto softOut = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, ribVerts, ribIndices, {}, softRib);
      const auto addPx = samplePixel(addOut.rgba, VfxGpuFixture::kExtent, 64U, 64U);
      const auto softPx = samplePixel(softOut.rgba, VfxGpuFixture::kExtent, 64U, 64U);
      CHECK(static_cast<int>(addPx[2]) > 160);
      CHECK(static_cast<int>(addPx[1]) > 140);
      CHECK(static_cast<int>(softPx[2]) > 150);
      CHECK(static_cast<int>(softPx[1]) > 130);
    }
  }

  fx.shutdown();
}

TEST_CASE("Spec 0289 R2: Scene directional lighting, SH ambient, and height fog on VFX particles & ribbons across Forward & Deferred (VVL=0)",
          "[vulkan_backend][gpu][vfx_particle]") {
  VfxGpuFixture fx;
  fx.init("Atlantis VFX F3 Lighting Fog GPU Test");

  Mesh backdrop = createVerticalQuadMesh(*fx.device, -6.0f, 6.0f, -6.0f, 6.0f, -5.0f);
  const std::vector<DrawItem> sceneItems{
      {.mesh = &backdrop, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()},
  };
  const CameraRig cam = makeLookAt({0.0f, 0.0f, 5.0f}, {0.0f, 0.0f, -5.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  // Neutral grey smoke billboard centered at Z = -2.0 (7 m from camera).
  const std::array<VfxParticleInstance, 1> greyParticle{{
      {.centerWidth = {0.0f, 0.0f, -2.0f, 4.0f},
       .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 4.0f},
       .rgbAlpha = {0.8f, 0.8f, 0.8f, 0.96f},
       .uvRect = {0.0f, 0.0f, 1.0f, 1.0f}},
  }};
  // Dark red smoke billboard at Z = -2.0 for unmistakable cyan height-fog shift.
  const std::array<VfxParticleInstance, 1> redSmoke{{
      {.centerWidth = {0.0f, 0.0f, -2.0f, 4.0f},
       .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 4.0f},
       .rgbAlpha = {0.9f, 0.05f, 0.05f, 0.96f},
       .uvRect = {0.0f, 0.0f, 1.0f, 1.0f}},
  }};
  // Additive warm spark at Z = -2.0 for fog emission attenuation check.
  const std::array<VfxParticleInstance, 1> warmSpark{{
      {.centerWidth = {0.0f, 0.0f, -2.0f, 4.0f},
       .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 4.0f},
       .rgbAlpha = {2.5f, 1.2f, 0.2f, 1.0f},
       .uvRect = {0.0f, 0.0f, 1.0f, 1.0f}},
  }};

  const CameraEnvOverrides warmSunEnv{
      .directionalLightCount = 1U,
      .sunDirection = {0.0f, -0.8f, -0.6f},
      .sunColor = {2.4f, 0.8f, 0.15f},
      .sunIntensity = 1.8f,
  };
  const CameraEnvOverrides darkEnv{
      .directionalLightCount = 0U,
      .sunIntensity = 0.0f,
      .shL0 = {0.02f, 0.02f, 0.02f},
  };
  const CameraEnvOverrides cyanFogEnv{
      .directionalLightCount = 1U,
      .sunColor = {1.0f, 1.0f, 1.0f},
      .sunIntensity = 1.5f,
      .fogColor = {0.05f, 1.2f, 1.6f},
      .fogDensity = 0.35f,
      .fogHeight = 0.0f,
      .fogHeightFalloff = 0.0f,
      .fogMaxOpacity = 0.92f,
  };

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    // 1. Directional lighting tint & dimming vs unlit (lightingInfluence == 0).
    const std::array<VfxBlendParticleRef, 1> unlitRef{{
        {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, -2.0f}),
         .instanceIndex = 0U,
         .renderMode = 0U,
         .proceduralShape = 0U,
         .lightingInfluence = 0.0f,
         .fogInfluence = 0.0f},
    }};
    const std::array<VfxBlendParticleRef, 1> litRef{{
        {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, -2.0f}),
         .instanceIndex = 0U,
         .renderMode = 0U,
         .proceduralShape = 0U,
         .lightingInfluence = 1.0f,
         .fogInfluence = 0.0f},
    }};
    const auto unlitSun = fx.render(path, cam, proj, sceneItems, greyParticle, unlitRef, {}, {}, {}, {}, {}, {}, warmSunEnv);
    const auto litWarmSun = fx.render(path, cam, proj, sceneItems, greyParticle, litRef, {}, {}, {}, {}, {}, {}, warmSunEnv);
    const auto litDark = fx.render(path, cam, proj, sceneItems, greyParticle, litRef, {}, {}, {}, {}, {}, {}, darkEnv);
    const auto pxUnlit = samplePixel(unlitSun.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    const auto pxWarm = samplePixel(litWarmSun.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    const auto pxDark = samplePixel(litDark.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    INFO("path=" << (path == RenderPath::Forward ? "Forward" : "Deferred")
                 << " unlit=(" << int(pxUnlit[0]) << "," << int(pxUnlit[1]) << "," << int(pxUnlit[2]) << ")"
                 << " warm=(" << int(pxWarm[0]) << "," << int(pxWarm[1]) << "," << int(pxWarm[2]) << ")"
                 << " dark=(" << int(pxDark[0]) << "," << int(pxDark[1]) << "," << int(pxDark[2]) << ")");
    // Unlit stays neutral grey even under warm sun.
    CHECK(std::abs(static_cast<int>(pxUnlit[0]) - static_cast<int>(pxUnlit[2])) <= 12);
    // Lit particle under warm sun becomes strongly warm (R >> B) and much brighter than dark env.
    CHECK(static_cast<int>(pxWarm[0]) > static_cast<int>(pxWarm[2]) + 50);
    CHECK(static_cast<int>(pxWarm[0]) > static_cast<int>(pxDark[0]) + 80);

    // 2. PremultipliedAlpha height fog shifts red smoke strongly toward cyan fog color.
    const std::array<VfxBlendParticleRef, 1> fogOffRef{{
        {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, -2.0f}),
         .instanceIndex = 0U,
         .renderMode = 0U,
         .proceduralShape = 0U,
         .lightingInfluence = 0.0f,
         .fogInfluence = 0.0f},
    }};
    const std::array<VfxBlendParticleRef, 1> fogOnRef{{
        {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, -2.0f}),
         .instanceIndex = 0U,
         .renderMode = 0U,
         .proceduralShape = 0U,
         .lightingInfluence = 0.0f,
         .fogInfluence = 1.0f},
    }};
    const auto smokeNoFog = fx.render(path, cam, proj, sceneItems, redSmoke, fogOffRef, {}, {}, {}, {}, {}, {}, cyanFogEnv);
    const auto smokeFogged = fx.render(path, cam, proj, sceneItems, redSmoke, fogOnRef, {}, {}, {}, {}, {}, {}, cyanFogEnv);
    const auto pxNoFog = samplePixel(smokeNoFog.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    const auto pxFogged = samplePixel(smokeFogged.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    CHECK(static_cast<int>(pxNoFog[0]) > static_cast<int>(pxNoFog[2]) + 80);
    CHECK(static_cast<int>(pxFogged[2]) > static_cast<int>(pxNoFog[2]) + 80);
    CHECK(static_cast<int>(pxFogged[1]) > static_cast<int>(pxNoFog[1]) + 70);

    // 3. Additive height fog attenuates emission so sparks dim cleanly in thick fog instead of glowing white.
    const std::array<VfxAdditiveBatch, 1> addNoFog{{
        {.firstInstance = 0U, .instanceCount = 1U, .renderMode = 0U, .proceduralShape = 0U, .fogInfluence = 0.0f},
    }};
    const std::array<VfxAdditiveBatch, 1> addFogged{{
        {.firstInstance = 0U, .instanceCount = 1U, .renderMode = 0U, .proceduralShape = 0U, .fogInfluence = 1.0f},
    }};
    const auto sparkNoFog = fx.render(path, cam, proj, sceneItems, warmSpark, {}, addNoFog, {}, {}, {}, {}, {}, cyanFogEnv);
    const auto sparkFogged = fx.render(path, cam, proj, sceneItems, warmSpark, {}, addFogged, {}, {}, {}, {}, {}, cyanFogEnv);
    const auto pxSparkClear = samplePixel(sparkNoFog.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    const auto pxSparkFog = samplePixel(sparkFogged.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    CHECK(static_cast<int>(pxSparkClear[0]) > static_cast<int>(pxSparkFog[0]) + 40);

    // 4. Lit + fogged soft & hard Ribbon on Forward & Deferred under Fatal VVL=0.
    using atlantis::renderer::VfxRibbonBatch;
    using atlantis::renderer::VfxRibbonVertex;
    const std::array<VfxRibbonVertex, 4> ribVerts{{
        {.positionSoftFade = {-2.5f, -0.6f, -2.0f, 0.5f}, .rgbAlpha = {0.9f, 0.08f, 0.08f, 0.96f}, .uvPad = {0.0f, 0.0f, 0.0f, 0.0f}},
        {.positionSoftFade = {-2.5f,  0.6f, -2.0f, 0.5f}, .rgbAlpha = {0.9f, 0.08f, 0.08f, 0.96f}, .uvPad = {0.0f, 1.0f, 0.0f, 0.0f}},
        {.positionSoftFade = {+2.5f, -0.6f, -2.0f, 0.5f}, .rgbAlpha = {0.9f, 0.08f, 0.08f, 0.96f}, .uvPad = {2.0f, 0.0f, 0.0f, 0.0f}},
        {.positionSoftFade = {+2.5f,  0.6f, -2.0f, 0.5f}, .rgbAlpha = {0.9f, 0.08f, 0.08f, 0.96f}, .uvPad = {2.0f, 1.0f, 0.0f, 0.0f}},
    }};
    const std::array<std::uint32_t, 6> ribIndices{0U, 1U, 2U, 2U, 1U, 3U};
    const std::array<VfxRibbonBatch, 1> softLitFogRib{{
        {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, -2.0f}),
         .firstIndex = 0U,
         .indexCount = 6U,
         .premultipliedAlpha = true,
         .pipeline = fx.vfxRibbonSoftBlendPipeline.get(),
         .lightingInfluence = 0.8f,
         .fogInfluence = 1.0f},
    }};
    const auto ribOut = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, ribVerts, ribIndices, {}, softLitFogRib, cyanFogEnv);
    const auto pxRib = samplePixel(ribOut.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    CHECK(static_cast<int>(pxRib[2]) > 110);  // fogged soft ribbon picks up strong cyan fog!
  }

  fx.shutdown();
}

TEST_CASE("Spec 0290 R2: Hardware-instanced 3D VFX Mesh particles (lit, fogged, additive) on Forward & Deferred under Fatal VVL=0",
          "[vulkan_backend][gpu][vfx_particle]") {
  VfxGpuFixture fx;
  fx.init("Atlantis VFX F4 Instanced Mesh Particles GPU Test");

  Mesh backdrop = createVerticalQuadMesh(*fx.device, -8.0f, 8.0f, -8.0f, 8.0f, -6.0f);
  std::vector<DrawItem> sceneItems{
      {.mesh = &backdrop, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};
  const CameraRig cam = makeLookAt({0.0f, 0.0f, 4.0f}, {0.0f, 0.0f, -6.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  using atlantis::renderer::VfxMeshBatch;
  using atlantis::renderer::VfxMeshInstance;
  const std::array<VfxMeshInstance, 1> cubeInst{{
      {.posScale = {0.0f, 0.0f, -1.5f, 2.2f},
       .quatRot = {0.0f, 0.0f, 0.0f, 1.0f},
       .rgbAlpha = {0.75f, 0.75f, 0.75f, 1.0f},
       .meshScaleRim = {1.0f, 1.0f, 1.0f, 0.5f},
       .uvRect = {0.0f, 0.0f, 1.0f, 1.0f}},
  }};
  const CameraEnvOverrides warmSunEnv{
      .directionalLightCount = 1U,
      .sunDirection = {0.0f, -0.3f, -0.95f},
      .sunColor = {2.4f, 0.75f, 0.12f},
      .sunIntensity = 2.0f,
  };
  const CameraEnvOverrides darkEnv{
      .directionalLightCount = 0U,
      .sunIntensity = 0.0f,
      .shL0 = {0.02f, 0.02f, 0.02f},
  };
  const CameraEnvOverrides cyanFogEnv{
      .directionalLightCount = 1U,
      .sunDirection = {0.0f, -0.3f, -0.95f},
      .sunColor = {1.0f, 1.0f, 1.0f},
      .sunIntensity = 1.6f,
      .fogColor = {0.05f, 1.25f, 1.65f},
      .fogDensity = 0.40f,
      .fogMaxOpacity = 0.92f,
  };

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const std::array<VfxMeshBatch, 1> litBlendBatch{{
        {.firstInstance = 0U,
         .instanceCount = 1U,
         .indexCount = fx.meshCubeIndexCount,
         .premultipliedAlpha = true,
         .vertexBuffer = fx.meshCubeVb.get(),
         .indexBuffer = fx.meshCubeIb.get(),
         .pipeline = fx.vfxMeshBlendPipeline.get(),
         .lightingInfluence = 1.0f,
         .fogInfluence = 0.0f},
    }};
    const std::array<VfxMeshBatch, 1> fogBlendBatch{{
        {.firstInstance = 0U,
         .instanceCount = 1U,
         .indexCount = fx.meshCubeIndexCount,
         .premultipliedAlpha = true,
         .vertexBuffer = fx.meshCubeVb.get(),
         .indexBuffer = fx.meshCubeIb.get(),
         .pipeline = fx.vfxMeshBlendPipeline.get(),
         .lightingInfluence = 0.0f,
         .fogInfluence = 1.0f},
    }};
    const std::array<VfxMeshBatch, 1> addBatch{{
        {.firstInstance = 0U,
         .instanceCount = 1U,
         .indexCount = fx.meshCubeIndexCount,
         .premultipliedAlpha = false,
         .vertexBuffer = fx.meshCubeVb.get(),
         .indexBuffer = fx.meshCubeIb.get(),
         .pipeline = fx.vfxMeshAdditivePipeline.get(),
         .lightingInfluence = 0.0f,
         .fogInfluence = 0.0f},
    }};

    const auto warmOut = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, {}, {}, {}, {}, warmSunEnv, cubeInst, litBlendBatch);
    const auto darkOut = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, {}, {}, {}, {}, darkEnv, cubeInst, litBlendBatch);
    const auto fogOut = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, {}, {}, {}, {}, cyanFogEnv, cubeInst, fogBlendBatch);
    const auto addOut = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, {}, {}, {}, {}, darkEnv, cubeInst, {}, addBatch);

    const auto pxWarm = samplePixel(warmOut.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    const auto pxDark = samplePixel(darkOut.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    const auto pxFog = samplePixel(fogOut.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    const auto pxAdd = samplePixel(addOut.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    INFO("path=" << (path == RenderPath::Forward ? "Forward" : "Deferred")
                 << " warm=(" << int(pxWarm[0]) << "," << int(pxWarm[1]) << "," << int(pxWarm[2]) << ")"
                 << " dark=(" << int(pxDark[0]) << "," << int(pxDark[1]) << "," << int(pxDark[2]) << ")"
                 << " fog=(" << int(pxFog[0]) << "," << int(pxFog[1]) << "," << int(pxFog[2]) << ")"
                 << " add=(" << int(pxAdd[0]) << "," << int(pxAdd[1]) << "," << int(pxAdd[2]) << ")");
    CHECK(static_cast<int>(pxWarm[0]) > static_cast<int>(pxWarm[2]) + 50);
    CHECK(static_cast<int>(pxWarm[0]) > static_cast<int>(pxDark[0]) + 70);
    CHECK(static_cast<int>(pxFog[2]) > 110);
    CHECK(static_cast<int>(pxAdd[0]) > static_cast<int>(pxDark[0]) + 60);
  }

  fx.shutdown();
}

TEST_CASE("Spec 0291 R2 & R4: Local point-light illumination on VFX sprites & 3D meshes, plus GPU Compute particle sim & depth collision across Forward & Deferred (VVL=0)",
          "[vulkan_backend][gpu][vfx_particle]") {
  VfxGpuFixture fx;
  fx.init("Atlantis VFX F5 Local Lights and GPU Compute Test");
  REQUIRE(fx.vfxGpuSimPipeline != nullptr);

  Mesh backdrop = createVerticalQuadMesh(*fx.device, -8.0f, 8.0f, -8.0f, 8.0f, -6.0f);
  std::vector<DrawItem> sceneItems{
      {.mesh = &backdrop, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};
  const CameraRig cam = makeLookAt({0.0f, 0.0f, 5.0f}, {0.0f, 0.0f, -6.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  const CameraEnvOverrides darkNoPt{
      .directionalLightCount = 0U,
      .sunIntensity = 0.0f,
      .pointLightCount = 0U,
      .shL0 = {0.01f, 0.01f, 0.01f},
  };
  const CameraEnvOverrides greenPtEnv{
      .directionalLightCount = 0U,
      .sunIntensity = 0.0f,
      .pointLightCount = 1U,
      .pointLightPos = {0.0f, 0.4f, 0.0f},
      .pointLightRange = 8.0f,
      .pointLightColor = {0.10f, 3.2f, 0.20f},
      .pointLightIntensity = 6.0f,
      .shL0 = {0.01f, 0.01f, 0.01f},
  };

  const std::array<VfxParticleInstance, 1> greySprite{{
      {.centerWidth = {0.0f, 0.0f, -1.5f, 3.6f},
       .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 3.6f},
       .rgbAlpha = {0.8f, 0.8f, 0.8f, 0.95f},
       .uvRect = {0.0f, 0.0f, 1.0f, 1.0f}},
  }};
  const std::array<VfxBlendParticleRef, 1> litSpriteRef{{
      {.sortDistanceSq = distSq(cam.position, {0.0f, 0.0f, -1.5f}),
       .instanceIndex = 0U,
       .renderMode = 0U,
       .proceduralShape = 0U,
       .lightingInfluence = 1.0f,
       .fogInfluence = 0.0f},
  }};
  using atlantis::renderer::VfxMeshBatch;
  using atlantis::renderer::VfxMeshInstance;
  const std::array<VfxMeshInstance, 1> greyCube{{
      {.posScale = {0.0f, 0.0f, -1.5f, 2.2f},
       .quatRot = {0.0f, 0.0f, 0.0f, 1.0f},
       .rgbAlpha = {0.8f, 0.8f, 0.8f, 1.0f},
       .meshScaleRim = {1.0f, 1.0f, 1.0f, 0.6f},
       .uvRect = {0.0f, 0.0f, 1.0f, 1.0f}},
  }};
  const std::array<VfxMeshBatch, 1> litCubeBatch{{
      {.firstInstance = 0U,
       .instanceCount = 1U,
       .indexCount = fx.meshCubeIndexCount,
       .premultipliedAlpha = true,
       .vertexBuffer = fx.meshCubeVb.get(),
       .indexBuffer = fx.meshCubeIb.get(),
       .pipeline = fx.vfxMeshBlendPipeline.get(),
       .lightingInfluence = 1.0f,
       .fogInfluence = 0.0f},
  }};

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    // 1. Local point light illuminates both VFX sprites and 3D VFX meshes on Forward & Deferred.
    const auto spriteDark = fx.render(path, cam, proj, sceneItems, greySprite, litSpriteRef, {}, {}, {}, {}, {}, {}, darkNoPt);
    const auto spritePt = fx.render(path, cam, proj, sceneItems, greySprite, litSpriteRef, {}, {}, {}, {}, {}, {}, greenPtEnv);
    const auto pxSpDark = samplePixel(spriteDark.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    const auto pxSpPt = samplePixel(spritePt.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    CHECK(static_cast<int>(pxSpPt[1]) > static_cast<int>(pxSpDark[1]) + 70);
    CHECK(static_cast<int>(pxSpPt[1]) > static_cast<int>(pxSpPt[0]) + 50);

    const auto meshDark = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, {}, {}, {}, {}, darkNoPt, greyCube, litCubeBatch);
    const auto meshPt = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, {}, {}, {}, {}, greenPtEnv, greyCube, litCubeBatch);
    const auto pxMDark = samplePixel(meshDark.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    const auto pxMPt = samplePixel(meshPt.rgba, VfxGpuFixture::kExtent, 64U, 64U);
    CHECK(static_cast<int>(pxMPt[1]) > static_cast<int>(pxMDark[1]) + 70);
    CHECK(static_cast<int>(pxMPt[1]) > static_cast<int>(pxMPt[0]) + 50);

    // 2. RenderGraph GPU Compute particle simulation (2048 particles, curl+vortex+depth collision Bounce) on Forward & Deferred.
    atlantis::renderer::VfxGpuEmitterParams params{};
    params.meta0 = {2048U, 0U, 512U, 509U};
    // flags: bit0=worldSpace, bit1=resetPool, bit2=stretched, bit3=depthValid
    // shape/col: emitShape=1(Sphere) | planeCol=1(Bounce)<<4 | depthCol=1(Bounce)<<8
    params.meta1 = {0U, (1U | 2U | 4U | 8U), (1U | (1U << 4U) | (1U << 8U)), (60U | (90U << 16U))};
    params.emitterPosScale = {0.0f, 0.0f, 0.5f, 1.0f};
    params.emitterNormalAndDt = {0.0f, 1.0f, 0.0f, 0.0166667f};
    params.localOffsetRadius = {0.0f, 0.0f, 0.0f, 0.8f};
    params.coneSpeedTilt = {1.0f, 0.5f, 1.8f, -0.5f};
    params.tiltSizeRot = {0.5f, 0.18f, 0.28f, 0.0f};
    params.rotAngStretch = {6.28f, -2.0f, 2.0f, 0.04f};
    params.stretchBuoyDragHdr = {0.05f, 0.2f, 0.3f, 4.0f};
    params.baseColorRgba = {1.0f, 0.55f, 0.12f, 1.0f};
    params.gravityAndTime = {0.0f, -1.2f, 0.0f, 0.0f};
    params.turbulenceAndVortex = {2.5f, 0.8f, 0.5f, 3.0f};
    params.vortexAndPlane = {0.4f, -3.0f, 0.55f, 0.2f};
    params.collisionAndFlip = {0.05f, 0.45f, 1.0f, 1.0f};
    params.depthExtentAndFlipFps = {128.0f, 128.0f, 0.0f, 0.0f};
    for (int i = 0; i < 4; ++i) params.sizeLut[i] = {1.0f, 1.0f, 1.0f, 1.0f};
    for (int i = 0; i < 16; ++i) params.colorLut[i] = {1.0f, 1.0f, 1.0f, 1.0f};

    std::memcpy(fx.vfxGpuParamsBuf->mappedData(), &params, sizeof(params));
    const std::array<atlantis::renderer::VfxGpuComputeBatch, 1> initBatch{{
        {.emitterParamIndex = 0U,
         .slotOffset = 0U,
         .slotCapacity = 2048U,
         .resetSlots = true,
         .renderMode = 1U,
         .proceduralShape = 1U,
         .premultipliedAlpha = false,
         .lightingInfluence = 0.0f,
         .fogInfluence = 0.0f},
    }};
    const auto gpuFrame0 = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, {}, {}, {}, {}, darkNoPt, {}, {}, {}, initBatch, false);
    const auto indCmd0 = fx.readbackIndirectCommand(0U);
    CHECK(indCmd0.indexCount == 6U);
    CHECK(indCmd0.instanceCount > 450U);
    CHECK(indCmd0.instanceCount <= 512U);  // Alive-list compaction: strictly <= 512 live vs 2048 slot capacity!

    // Step 4 more simulation frames with resetPool = 0 and depth collision active.
    std::vector<std::uint8_t> finalRgba = gpuFrame0.rgba;
    for (int step = 1; step <= 4; ++step) {
      params.meta0[1] = static_cast<std::uint32_t>(512 * step);  // spawnBegin
      params.meta0[2] = 64U;                                     // spawnCount
      params.meta1[0] = static_cast<std::uint32_t>(step);        // tickIndex
      params.meta1[1] = (1U | 4U | 8U);                          // keep live particles (reset bit cleared)
      params.gravityAndTime[3] = static_cast<float>(step) * 0.0166667f;
      std::memcpy(fx.vfxGpuParamsBuf->mappedData(), &params, sizeof(params));
      const std::array<atlantis::renderer::VfxGpuComputeBatch, 1> stepBatch{{
          {.emitterParamIndex = 0U,
           .slotOffset = 0U,
           .slotCapacity = 2048U,
           .resetSlots = false,
           .renderMode = 1U,
           .proceduralShape = 1U,
           .premultipliedAlpha = false,
           .lightingInfluence = 0.0f,
           .fogInfluence = 0.0f},
      }};
      finalRgba = fx.render(path, cam, proj, sceneItems, {}, {}, {}, {}, {}, {}, {}, {}, darkNoPt, {}, {}, {}, stepBatch, true).rgba;
    }

    const auto indCmd4 = fx.readbackIndirectCommand(0U);
    CHECK(indCmd4.indexCount == 6U);
    CHECK(indCmd4.instanceCount > 500U);
    CHECK(indCmd4.instanceCount <= 768U);  // 512 + 4*64 max live particles; zero dead-slot vertex invocations!

    int maxRed = 0;
    int brightCount = 0;
    for (std::uint32_t y = 16; y < 112; ++y) {
      for (std::uint32_t x = 16; x < 112; ++x) {
        const auto px = samplePixel(finalRgba, VfxGpuFixture::kExtent, x, y);
        if (px[0] > maxRed) maxRed = px[0];
        if (px[0] > 140) ++brightCount;
      }
    }
    INFO("GPU Compute path=" << (path == RenderPath::Forward ? "Forward" : "Deferred")
                             << " maxRed=" << maxRed << " brightCount=" << brightCount);
    CHECK(maxRed > 160);
    CHECK(brightCount > 20);
  }

  fx.shutdown();
}

TEST_CASE("Spec 0302 R2: RenderGraph GPU particle state buffer growth migration preserves surviving emitter live particles (VVL=0)",
          "[vulkan_backend][gpu][vfx_particle]") {
  VfxGpuFixture fx;
  fx.init("Atlantis VFX GPU State Migration Test");
  REQUIRE(fx.vfxGpuSimPipeline != nullptr);

  Mesh backdrop = createVerticalQuadMesh(*fx.device, -8.0f, 8.0f, -8.0f, 8.0f, -6.0f);
  std::vector<DrawItem> sceneItems{
      {.mesh = &backdrop, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()}};
  const CameraRig cam = makeLookAt({0.0f, 0.0f, 5.0f}, {0.0f, 0.0f, -6.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);
  const CameraEnvOverrides darkEnv{
      .directionalLightCount = 0U, .sunIntensity = 0.0f, .pointLightCount = 0U, .shL0 = {0.01f, 0.01f, 0.01f}};

  // Step 0: Spawn 256 burst-only particles in Emitter A at [0, 512) inside initial 2048-slot state buffer.
  atlantis::renderer::VfxGpuEmitterParams paramsA{};
  paramsA.meta0 = {512U, 0U, 256U, 901U};
  paramsA.meta1 = {0U, (1U | 2U | 8U), 1U, (60U | (60U << 16U))};  // resetPool = 1
  paramsA.emitterPosScale = {-1.0f, 0.0f, 0.5f, 1.0f};
  paramsA.emitterNormalAndDt = {0.0f, 1.0f, 0.0f, 0.0166667f};
  paramsA.localOffsetRadius = {0.0f, 0.0f, 0.0f, 0.5f};
  paramsA.coneSpeedTilt = {0.5f, 0.2f, 0.6f, -0.3f};
  paramsA.tiltSizeRot = {0.3f, 0.20f, 0.28f, 0.0f};
  paramsA.rotAngStretch = {0.0f, 0.0f, 0.0f, 0.0f};
  paramsA.stretchBuoyDragHdr = {0.05f, 0.0f, 0.1f, 4.0f};
  paramsA.baseColorRgba = {1.0f, 0.4f, 0.1f, 1.0f};
  paramsA.gravityAndTime = {0.0f, 0.0f, 0.0f, 0.0f};
  paramsA.collisionAndFlip = {0.05f, 0.45f, 1.0f, 1.0f};
  paramsA.depthExtentAndFlipFps = {128.0f, 128.0f, 0.0f, 0.0f};
  for (int i = 0; i < 4; ++i) paramsA.sizeLut[i] = {1.0f, 1.0f, 1.0f, 1.0f};
  for (int i = 0; i < 16; ++i) paramsA.colorLut[i] = {1.0f, 1.0f, 1.0f, 1.0f};
  std::memcpy(fx.vfxGpuParamsBuf->mappedData(), &paramsA, sizeof(paramsA));

  const std::array<atlantis::renderer::VfxGpuComputeBatch, 1> initBatchA{{
      {.emitterParamIndex = 0U, .slotOffset = 0U, .slotCapacity = 512U, .resetSlots = true, .premultipliedAlpha = false},
  }};
  (void)fx.render(RenderPath::Forward, cam, proj, sceneItems, {}, {}, {}, {}, {}, {}, {}, {}, darkEnv, {}, {}, {},
                  initBatchA, false);
  const auto indBefore = fx.readbackIndirectCommand(0U);
  REQUIRE(indBefore.instanceCount == 256U);

  // Step 1: Allocate a brand-new resized 4096-slot state + instance buffer and migrate Emitter A's 512 slots
  // via VfxRenderInput::gpuPrevStateBuffer while spawning new Emitter B at [512, 1024) with resetSlots = true.
  // Emitter A has spawnCount = 0 and resetSlots = false, so its 256 live particles survive ONLY if migration runs!
  auto newStateRes = fx.device->createBuffer({
      .purpose = BufferPurpose::StorageReadWrite,
      .sizeBytes = sizeof(atlantis::renderer::VfxGpuParticleState) * 4096U,
      .memoryUsage = atlantis::rhi::BufferMemoryUsage::DeviceLocal,
  });
  auto newInstRes = fx.device->createBuffer({
      .purpose = BufferPurpose::StorageReadWrite,
      .sizeBytes = sizeof(VfxParticleInstance) * 4096U,
      .memoryUsage = atlantis::rhi::BufferMemoryUsage::DeviceLocal,
  });
  REQUIRE(newStateRes.isOk());
  REQUIRE(newInstRes.isOk());

  paramsA.meta0[1] = 256U;
  paramsA.meta0[2] = 0U;          // ZERO new spawns for A!
  paramsA.meta1[0] = 1U;
  paramsA.meta1[1] = (1U | 8U);   // resetPool = 0!
  paramsA.gravityAndTime[3] = 0.0166667f;

  atlantis::renderer::VfxGpuEmitterParams paramsB = paramsA;
  paramsB.meta0 = {512U, 0U, 128U, 902U};
  paramsB.meta1 = {0U, (1U | 2U | 8U), 1U, (60U | (60U << 16U))};  // resetPool = 1 for new Emitter B
  paramsB.emitterPosScale = {1.0f, 0.0f, 0.5f, 1.0f};
  paramsB.baseColorRgba = {0.1f, 0.6f, 1.0f, 1.0f};

  std::array<atlantis::renderer::VfxGpuEmitterParams, 2> bothParams{paramsA, paramsB};
  std::memcpy(fx.vfxGpuParamsBuf->mappedData(), bothParams.data(), sizeof(bothParams));

  const std::array<atlantis::renderer::VfxGpuComputeBatch, 2> migrateBatches{{
      {.emitterParamIndex = 0U, .slotOffset = 0U, .slotCapacity = 512U, .resetSlots = false, .premultipliedAlpha = false},
      {.emitterParamIndex = 1U, .slotOffset = 512U, .slotCapacity = 512U, .resetSlots = true, .premultipliedAlpha = false},
  }};

  const auto lightView = makeLookAt({4.0f, 12.0f, 4.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}).view;
  const auto lightProj = makeOrtho(10.0f, 10.0f, 1.0f, 30.0f);
  writeCameraAndLightUniform(*fx.cameraBuf, fx.pipeline->shadowLightSpaceBuffer(), cam, proj, lightView, lightProj, darkEnv);
  const PreparedLiveView prepared = fx.pipeline->prepareLiveView(
      fx.view,
      LiveViewPrepareInput{
          .extent = VfxGpuFixture::kExtent,
          .targetFormat = Format::Rgba8Unorm,
          .renderPathRequest = RenderPath::Deferred,
          .camera = {.view = cam.view, .projection = proj, .worldMatrix = cam.world, .worldPosition = cam.position},
          .hasDirectionalLight = true,
          .drawItems = sceneItems,
          .materialsAddedThisFrame = true,
          .sceneGeneration = 1,
          .enableDeferredPath = true,
          .preserveSampleableDepth = true,
          .hasVfxParticles = true,
      });
  REQUIRE(prepared.deferredActive);

  VfxRenderInput vfxInput{
      .blendPipeline = *fx.vfxBlendPipeline,
      .additivePipeline = *fx.vfxAdditivePipeline,
      .defaultWhiteTexture = *fx.whiteTex,
      .defaultSampler = *fx.linearClampSampler,
      .quadVertexBuffer = *fx.quadVb,
      .quadIndexBuffer = *fx.quadIb,
      .instanceBuffer = *fx.instanceVb,
      .depthSampler = fx.nearestClampSampler.get(),
      .gpuSimPipeline = fx.vfxGpuSimPipeline.get(),
      .gpuParamsBuffer = fx.vfxGpuParamsBuf.get(),
      .gpuStateBuffer = newStateRes.value().get(),
      .gpuInstanceBuffer = newInstRes.value().get(),
      .gpuIndirectBuffer = fx.vfxGpuIndirectBuf.get(),
      .gpuIndirectInitBuffer = fx.vfxGpuIndirectInitBuf.get(),
      .gpuIndirectResetBytes = migrateBatches.size() * sizeof(atlantis::renderer::VfxDrawIndexedIndirectCommand),
      .gpuStateIncoming = ResourceState::Undefined,
      .gpuPrevStateBuffer = fx.vfxGpuStateBuf.get(),
      .gpuPrevStateIncoming = ResourceState::ComputeShaderRead,
      .gpuStateMigrateBytes = 512U * sizeof(atlantis::renderer::VfxGpuParticleState),
      .gpuHdrTarget = fx.vfxGpuHdrTarget.get(),
      .gpuCopyPipeline = fx.vfxGpuCopyPipeline.get(),
      .gpuBlendPipeline = fx.vfxGpuBlendPipeline.get(),
      .gpuAdditivePipeline = fx.vfxGpuAdditivePipeline.get(),
      .gpuBatches = migrateBatches,
  };

  {
    auto target = fx.offscreen->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = fx.device->createCommandList();
    REQUIRE(cmd.isOk());
    (void)fx.pipeline->recordLiveView(
        fx.view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *fx.cameraBuf,
            .outputTransformPipeline = *fx.pipeline->outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = sceneItems,
            .shadowCasterDrawItems = sceneItems,
            .finalColorState = ResourceState::TransferSource,
            .vfxParticles = &vfxInput,
        });
    REQUIRE(fx.device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(fx.device->waitIdle().isOk());
  }

  // Emitter A must still have all 256 live particles after buffer resize + migration; Emitter B has 128 new particles!
  const auto indAfterA = fx.readbackIndirectCommand(0U);
  const auto indAfterB = fx.readbackIndirectCommand(1U);
  CHECK(indAfterA.instanceCount == 256U);
  CHECK(indAfterB.instanceCount == 128U);

  fx.shutdown();
}

TEST_CASE("Multiple soft-blend and soft-additive VFX runs sharing one pipeline reuse memoized depth binding cleanly (VVL=0)",
          "[vulkan_backend][gpu][vfx_particle]") {
  VfxGpuFixture fx;
  fx.init("Atlantis VFX Multi-Run Soft Depth Memo Test");

  Mesh wall = createVerticalQuadMesh(*fx.device, -8.0f, 8.0f, -8.0f, 8.0f, -4.0f);
  const std::vector<DrawItem> sceneItems{
      {.mesh = &wall, .material = fx.opaqueMat.get(), .objectToWorld = makeIdentity()},
  };
  const CameraRig cam = makeLookAt({0.0f, 0.0f, 5.0f}, {0.0f, 0.0f, -5.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 40.0f);

  // Two soft-blend particles sharing the default softBlendPipeline with distinct
  // lightingInfluence/fogInfluence (forcing 2 separate runs in recordBlendSpriteSpan),
  // plus two soft-additive batches sharing the default softAdditivePipeline in the
  // same CommandList recording. Before memoizing bindDepthTexture(), the 2nd draw
  // updated vfx_particle_soft_pma/set without UPDATE_AFTER_BIND and invalidated the
  // recording VkCommandBuffer under Fatal VVL.
  const std::array<VfxParticleInstance, 4> instances{{
      // 0: Left soft-blend red smoke (run 1)
      {.centerWidth = {-1.3f, 0.0f, 1.2f, 1.8f},
       .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 1.8f},
       .rgbAlpha = {2.4f, 0.2f, 0.2f, 0.92f},
       .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
       .nextUvAndParams = {0.0f, 0.0f, 0.0f, 1.0f}},
      // 1: Right soft-blend green smoke (run 2: distinct lightingInfluence breaks batching)
      {.centerWidth = {+1.3f, 0.0f, 1.2f, 1.8f},
       .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 1.8f},
       .rgbAlpha = {0.2f, 2.4f, 0.2f, 0.92f},
       .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
       .nextUvAndParams = {0.0f, 0.0f, 0.0f, 1.0f}},
      // 2: Top soft-additive cyan glow (batch 1)
      {.centerWidth = {0.0f, +1.3f, 1.2f, 1.2f},
       .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 1.2f},
       .rgbAlpha = {0.1f, 1.6f, 2.2f, 0.90f},
       .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
       .nextUvAndParams = {0.0f, 0.0f, 0.0f, 0.8f}},
      // 3: Bottom soft-additive amber glow (batch 2)
      {.centerWidth = {0.0f, -1.3f, 1.2f, 1.2f},
       .axisOrAngleHeight = {0.0f, 0.0f, 0.0f, 1.2f},
       .rgbAlpha = {2.2f, 1.3f, 0.1f, 0.90f},
       .uvRect = {0.0f, 0.0f, 1.0f, 1.0f},
       .nextUvAndParams = {0.0f, 0.0f, 0.0f, 0.8f}},
  }};

  const std::array<VfxBlendParticleRef, 2> softBlendRefs{{
      {.sortDistanceSq = distSq(cam.position, {-1.3f, 0.0f, 1.2f}),
       .instanceIndex = 0U,
       .renderMode = 0U,
       .proceduralShape = 0U,
       .lightingInfluence = 0.92f,
       .fogInfluence = 0.85f},
      {.sortDistanceSq = distSq(cam.position, {+1.3f, 0.0f, 1.2f}),
       .instanceIndex = 1U,
       .renderMode = 0U,
       .proceduralShape = 0U,
       .lightingInfluence = 0.70f,
       .fogInfluence = 0.55f},
  }};
  const std::array<VfxAdditiveBatch, 2> softAddBatches{{
      {.firstInstance = 2U, .instanceCount = 1U, .renderMode = 0U, .proceduralShape = 0U, .lightingInfluence = 0.0f, .fogInfluence = 0.2f},
      {.firstInstance = 3U, .instanceCount = 1U, .renderMode = 0U, .proceduralShape = 0U, .lightingInfluence = 0.1f, .fogInfluence = 0.4f},
  }};

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto out = fx.render(path, cam, proj, sceneItems, instances, {}, {}, softBlendRefs, {}, {}, {}, {}, {},
                               {}, {}, {}, {}, false, softAddBatches);
    const auto leftPx = samplePixel(out.rgba, VfxGpuFixture::kExtent, 26U, 64U);
    const auto rightPx = samplePixel(out.rgba, VfxGpuFixture::kExtent, 102U, 64U);
    const auto topPx = samplePixel(out.rgba, VfxGpuFixture::kExtent, 64U, 26U);
    const auto bottomPx = samplePixel(out.rgba, VfxGpuFixture::kExtent, 64U, 102U);
    INFO("path=" << (path == RenderPath::Forward ? "Forward" : "Deferred")
                 << " left=(" << int(leftPx[0]) << "," << int(leftPx[1]) << "," << int(leftPx[2]) << ")"
                 << " right=(" << int(rightPx[0]) << "," << int(rightPx[1]) << "," << int(rightPx[2]) << ")"
                 << " top=(" << int(topPx[0]) << "," << int(topPx[1]) << "," << int(topPx[2]) << ")"
                 << " bottom=(" << int(bottomPx[0]) << "," << int(bottomPx[1]) << "," << int(bottomPx[2]) << ")");
    CHECK(static_cast<int>(leftPx[0]) > static_cast<int>(leftPx[1]) + 80);
    CHECK(static_cast<int>(rightPx[1]) > static_cast<int>(rightPx[0]) + 80);
    CHECK(static_cast<int>(topPx[2]) > static_cast<int>(topPx[0]) + 60);
    CHECK(static_cast<int>(bottomPx[0]) > static_cast<int>(bottomPx[2]) + 60);
  }

  fx.shutdown();
}
