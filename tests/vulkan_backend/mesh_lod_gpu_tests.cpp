// Spec 0283 / ADR 0320: headless real-GPU verification of Renderer-native MeshLodGroup
// under Fatal Vulkan Validation Layers (Forward & Deferred parity, automatic screen-height
// LOD0/LOD1/LOD2 switching + per-LOD instancing coalescing, GPU-skinned LOD0 <-> LOD1
// pose continuity sharing one jointPaletteBuffer, shadowLodBias, forcedLod, cullScreenHeight,
// and zero-LOD bit-identical output).

#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/mesh_lod.h>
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

using atlantis::asset_system::kMeshArtifactColorOffsetBytes;
using atlantis::asset_system::kMeshArtifactNormalOffsetBytes;
using atlantis::asset_system::kMeshArtifactPositionOffsetBytes;
using atlantis::asset_system::kMeshArtifactTangentOffsetBytes;
using atlantis::asset_system::kMeshArtifactUv0OffsetBytes;
using atlantis::asset_system::kMeshArtifactVertexStrideBytes;
using atlantis::renderer::DrawItem;
using atlantis::renderer::FrameDrawStats;
using atlantis::renderer::kInvalidLodHysteresisSlot;
using atlantis::renderer::LiveViewPrepareInput;
using atlantis::renderer::LiveViewRecordBindings;
using atlantis::renderer::LodCameraParams;
using atlantis::renderer::Material;
using atlantis::renderer::MaterialAlphaMode;
using atlantis::renderer::MaterialEnvironmentBinding;
using atlantis::renderer::MaterialPushConstantLayout;
using atlantis::renderer::Mesh;
using atlantis::renderer::MeshLodGroup;
using atlantis::renderer::MeshLodLevel;
using atlantis::renderer::PreparedLiveView;
using atlantis::renderer::RenderPath;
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
using atlantis::rhi::ResourceState;
using atlantis::rhi::SampledTexture;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::Sampler;
using atlantis::rhi::VertexAttributeFormat;
using atlantis::rhi::VertexInputLayout;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformBytes = 14704;

struct MeshVertex60 {
  float pos[3];
  float color[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(sizeof(MeshVertex60) == kMeshArtifactVertexStrideBytes);

struct GpuSkinVertex24 {
  std::uint16_t joints[4]{0, 0, 0, 0};
  float weights[4]{1.0f, 0.0f, 0.0f, 0.0f};
};
static_assert(sizeof(GpuSkinVertex24) == 24);

struct SkinMatrix3x4 {
  float row0[4]{1.0f, 0.0f, 0.0f, 0.0f};
  float row1[4]{0.0f, 1.0f, 0.0f, 0.0f};
  float row2[4]{0.0f, 0.0f, 1.0f, 0.0f};
};
static_assert(sizeof(SkinMatrix3x4) == 48);

[[nodiscard]] VertexInputLayout pbrNormalMapLayout60() {
  return {sizeof(MeshVertex60),
          {{0, kMeshArtifactPositionOffsetBytes, VertexAttributeFormat::Float3},
           {1, kMeshArtifactUv0OffsetBytes, VertexAttributeFormat::Float2},
           {2, kMeshArtifactNormalOffsetBytes, VertexAttributeFormat::Float3},
           {3, kMeshArtifactTangentOffsetBytes, VertexAttributeFormat::Float4}}};
}

[[nodiscard]] VertexInputLayout shadowPosLayout60() {
  return {sizeof(MeshVertex60), {{0, kMeshArtifactPositionOffsetBytes, VertexAttributeFormat::Float3}}};
}

[[nodiscard]] VertexInputLayout unlitUvLayout60() {
  return {sizeof(MeshVertex60),
          {{0, kMeshArtifactPositionOffsetBytes, VertexAttributeFormat::Float3},
           {1, kMeshArtifactUv0OffsetBytes, VertexAttributeFormat::Float2}}};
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

[[nodiscard]] std::array<float, 16> makeTranslation(float tx, float ty, float tz) {
  return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, tx, ty, tz, 1};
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

// Builds a front-facing (+Z normal) grid quad [-halfSize, +halfSize]^2 with `cells x cells` subdivisions.
// Using distinct subdivision counts ensures distinct vertex/skin buffer sizes across LOD levels!
[[nodiscard]] Mesh makeFrontGridMesh(Device& device, float halfSize, std::uint32_t cells,
                                     std::uint32_t* outVertexCount = nullptr) {
  const std::uint32_t stride = cells + 1U;
  std::vector<MeshVertex60> verts;
  verts.reserve(static_cast<std::size_t>(stride) * stride);
  for (std::uint32_t iy = 0; iy <= cells; ++iy) {
    const float v = static_cast<float>(iy) / static_cast<float>(cells);
    const float y = -halfSize + (2.0f * halfSize) * v;
    for (std::uint32_t ix = 0; ix <= cells; ++ix) {
      const float u = static_cast<float>(ix) / static_cast<float>(cells);
      const float x = -halfSize + (2.0f * halfSize) * u;
      verts.push_back(MeshVertex60{
          .pos = {x, y, 0.0f},
          .color = {1.0f, 1.0f, 1.0f},
          .uv = {u, v},
          .normal = {0.0f, 0.0f, 1.0f},
          .tangent = {1.0f, 0.0f, 0.0f, 1.0f},
      });
    }
  }
  std::vector<std::uint16_t> indices;
  indices.reserve(static_cast<std::size_t>(cells) * cells * 6U);
  for (std::uint32_t iy = 0; iy < cells; ++iy) {
    for (std::uint32_t ix = 0; ix < cells; ++ix) {
      const auto a = static_cast<std::uint16_t>(iy * stride + ix);
      const auto b = static_cast<std::uint16_t>(a + 1U);
      const auto c = static_cast<std::uint16_t>(a + stride);
      const auto d = static_cast<std::uint16_t>(c + 1U);
      indices.push_back(a);
      indices.push_back(b);
      indices.push_back(d);
      indices.push_back(a);
      indices.push_back(d);
      indices.push_back(c);
    }
  }
  if (outVertexCount != nullptr) *outVertexCount = static_cast<std::uint32_t>(verts.size());

  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = verts.size() * sizeof(MeshVertex60)});
  REQUIRE(vb.isOk());
  std::memcpy(vb.value()->mappedData(), verts.data(), verts.size() * sizeof(MeshVertex60));
  auto ib = device.createBuffer({.purpose = BufferPurpose::Index,
                                 .sizeBytes = indices.size() * sizeof(std::uint16_t),
                                 .indexType = IndexType::Uint16});
  REQUIRE(ib.isOk());
  std::memcpy(ib.value()->mappedData(), indices.data(), indices.size() * sizeof(std::uint16_t));
  return Mesh(std::move(vb.value()), std::move(ib.value()), static_cast<std::uint32_t>(indices.size()),
              {0.0f, 0.0f, 0.0f},
              atlantis::renderer::MeshLocalBounds{{-halfSize, -halfSize, -0.05f}, {halfSize, halfSize, 0.05f}});
}

[[nodiscard]] std::unique_ptr<Buffer> makeConstantJointSkinBuffer(Device& device, std::uint32_t vertexCount,
                                                                  std::uint16_t jointIndex) {
  auto buf = device.createBuffer(
      {.purpose = BufferPurpose::Vertex, .sizeBytes = static_cast<std::size_t>(vertexCount) * sizeof(GpuSkinVertex24)});
  REQUIRE(buf.isOk());
  auto* dst = static_cast<GpuSkinVertex24*>(buf.value()->mappedData());
  for (std::uint32_t i = 0; i < vertexCount; ++i) {
    dst[i] = GpuSkinVertex24{.joints = {jointIndex, 0, 0, 0}, .weights = {1.0f, 0.0f, 0.0f, 0.0f}};
  }
  return std::move(buf.value());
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
  builder.setExecute(pass, [&](atlantis::rhi::CommandList& c) { c.copyBufferToTexture(*staging.value(), *tex.value()); });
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
  const std::array<float, 8> dirLight{0.0f, -0.25f, -0.968f, 0.0f, 1.0f, 0.98f, 0.95f, 2.5f};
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
  builder.setExecute(pass, [&](atlantis::rhi::CommandList& c) { c.copyRenderTargetToBuffer(target, *readback.value()); });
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

[[nodiscard]] std::size_t countBrightPixels(const std::vector<std::uint8_t>& rgba, std::uint8_t threshold = 100) {
  std::size_t count = 0;
  for (std::size_t i = 0; i < rgba.size(); i += 4U) {
    if (rgba[i] > threshold || rgba[i + 1] > threshold || rgba[i + 2] > threshold) ++count;
  }
  return count;
}

struct LodGpuFixture {
  std::unique_ptr<Device> device;
  std::optional<SceneRenderPipeline> pipeline;
  SceneRenderView view;
  std::unique_ptr<atlantis::rhi::OffscreenTarget> offscreen;
  std::unique_ptr<Buffer> cameraBuf;
  std::unique_ptr<Sampler> matSampler;
  std::unique_ptr<SampledTexture> brightTex;
  std::unique_ptr<SampledTexture> flatNormalTex;
  std::unique_ptr<SampledTexture> whiteTex;
  std::unique_ptr<Material> opaqueMat;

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
    shaders.pbrDirectLitNormalMap = loadPair("pbr_direct_lit_normal_map", pbrNormalMapLayout60());
    shaders.unlitTextured = loadPair("textured_quad", unlitUvLayout60());
    shaders.shadowCast = loadPair("shadow_cast", shadowPosLayout60());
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

    const std::array<std::uint8_t, 4> brightPx{60, 230, 120, 255};
    const std::array<std::uint8_t, 4> normalPx{128, 128, 255, 255};
    const std::array<std::uint8_t, 4> whitePx{255, 255, 255, 255};
    brightTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, brightPx);
    flatNormalTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, normalPx);
    whiteTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, whitePx);

    auto opaquePipe = device->createPipeline({
        .vertexShader = {pipeline->shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                         pipeline->shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
        .fragmentShader = {pipeline->shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                           pipeline->shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
        .vertexInputLayout = pbrNormalMapLayout60(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128,
        .sampledTextureBindingCount = 4,
    });
    REQUIRE(opaquePipe.isOk());
    opaqueMat = std::make_unique<Material>(
        std::move(opaquePipe.value()), MaterialPushConstantLayout::PbrDirectLit, brightTex.get(), matSampler.get(),
        std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.80f, MaterialEnvironmentBinding::None,
        flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());
  }

  struct RenderResult {
    std::vector<std::uint8_t> rgba;
    FrameDrawStats stats{};
  };

  RenderResult render(RenderPath path, const CameraRig& cam, const std::array<float, 16>& proj,
                      std::vector<DrawItem> items, std::optional<LodCameraParams> lodCam,
                      Buffer* jointPalette = nullptr) {
    const auto lightView = makeLookAt({0.0f, 4.0f, 10.0f}, {0.0f, 0.0f, -10.0f}, {0.0f, 1.0f, 0.0f}).view;
    const auto lightProj = makeOrtho(30.0f, 30.0f, 1.0f, 60.0f);
    writeCameraAndLightUniform(*cameraBuf, pipeline->shadowLightSpaceBuffer(), cam, proj, lightView, lightProj);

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
        });
    if (path == RenderPath::Deferred) {
      REQUIRE(prepared.deferredActive);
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
            .skinJointPaletteBuffer = jointPalette,
            .lodCamera = lodCam,
        });
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    return {.rgba = readbackTarget(*device, *target.value(), kExtent), .stats = end.stats};
  }

  void shutdown() {
    view.retire();
    if (pipeline) pipeline->shutdown();
    if (device) REQUIRE(device->waitIdle().isOk());
  }
};

}  // namespace

TEST_CASE("Spec 0283: MeshLodGroup coalesces per-LOD instancing, enforces forcedLod/cull/shadowLodBias, and preserves zero-LOD identity on Forward and Deferred",
          "[vulkan_backend][gpu][mesh_lod]") {
  LodGpuFixture fx;
  fx.init("Atlantis MeshLodGroup Instancing GPU Test");

  // Three distinct sizes so LOD selection changes rendered pixel coverage visibly.
  Mesh lod0Mesh = makeFrontGridMesh(*fx.device, 1.0f, 4U);
  Mesh lod1Mesh = makeFrontGridMesh(*fx.device, 0.55f, 2U);
  Mesh lod2Mesh = makeFrontGridMesh(*fx.device, 0.20f, 1U);

  MeshLodGroup group{};
  group.levelCount = 3;
  group.levels[0] = MeshLodLevel{.mesh = &lod0Mesh, .minScreenHeight = 0.45f};
  group.levels[1] = MeshLodLevel{.mesh = &lod1Mesh, .minScreenHeight = 0.16f};
  group.levels[2] = MeshLodLevel{.mesh = &lod2Mesh, .minScreenHeight = 0.00f};
  group.hysteresis = 0.02f;
  group.shadowLodBias = 2;  // Forces all shadow casters onto LOD2 (single instanced shadow draw!)
  group.cullScreenHeight = 0.0f;
  group.boundingRadiusOverride = 1.0f;

  const CameraRig cam = makeLookAt({0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, -10.0f}, {0.0f, 1.0f, 0.0f});
  // fovY such that |P[5]| = 2.0 => screenHeight = 2.0 / d.
  const auto proj = makePerspective(2.0f * std::atan(0.5f), 1.0f, 0.2f, 60.0f);

  // 6 entities: 2 close (d = 3.5 -> h = 0.57 -> LOD0), 2 mid (d = 9 -> h = 0.22 -> LOD1), 2 far (d = 22 -> h = 0.09 -> LOD2).
  const std::array<std::array<float, 3>, 6> positions{{
      {-1.2f, -0.5f, -3.5f}, {+1.2f, -0.5f, -3.5f},
      {-2.4f, +1.4f, -9.0f}, {+2.4f, +1.4f, -9.0f},
      {-4.5f, +4.0f, -22.0f}, {+4.5f, +4.0f, -22.0f},
  }};

  std::vector<DrawItem> baseItems;
  for (const auto& p : positions) {
    baseItems.push_back(DrawItem{
        .mesh = &lod0Mesh,
        .material = fx.opaqueMat.get(),
        .objectToWorld = makeTranslation(p[0], p[1], p[2]),
    });
  }

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    // 1. Zero-LOD baseline vs lodCamera with no lodGroup attached: bit-identical and 1 instanced draw!
    const auto base = fx.render(path, cam, proj, baseItems, std::nullopt);
    const auto noGroupWithCam = fx.render(
        path, cam, proj, baseItems,
        LodCameraParams{.cameraWorldPosition = cam.position, .projectionYScale = std::fabs(proj[5])});
    CHECK(noGroupWithCam.rgba == base.rgba);
    CHECK(noGroupWithCam.stats.mainPassDrawCalls == 1U);
    CHECK(noGroupWithCam.stats.primaryLodCounts == std::array<std::uint32_t, 4>{0U, 0U, 0U, 0U});

    // 2. Attach MeshLodGroup: 2x LOD0 + 2x LOD1 + 2x LOD2 coalesce into 3 instanced main draws,
    //    and shadowLodBias=2 collapses all 6 shadow casters into 1 instanced shadow draw!
    std::array<std::uint8_t, 6> slots;
    slots.fill(kInvalidLodHysteresisSlot);
    std::vector<DrawItem> lodItems = baseItems;
    for (std::size_t i = 0; i < lodItems.size(); ++i) {
      lodItems[i].lodGroup = &group;
      lodItems[i].lodHysteresisSlot = &slots[i];
    }

    const LodCameraParams autoCam{.cameraWorldPosition = cam.position, .projectionYScale = std::fabs(proj[5])};
    const auto autoRes = fx.render(path, cam, proj, lodItems, autoCam);
    CHECK(autoRes.stats.primaryDrawn == 6U);
    CHECK(autoRes.stats.primaryLodCounts == std::array<std::uint32_t, 4>{2U, 2U, 2U, 0U});
    CHECK(autoRes.stats.primaryLodCulled == 0U);
    CHECK(autoRes.stats.mainPassDrawCalls == 3U);
    CHECK(autoRes.stats.shadowPassDrawCalls == 1U);
    CHECK(slots == std::array<std::uint8_t, 6>{0U, 0U, 1U, 1U, 2U, 2U});
    CHECK(countBrightPixels(autoRes.rgba) < countBrightPixels(base.rgba));

    // 3. forcedLod = 2 forces all 6 into 1 instanced draw and shrinks coverage further!
    LodCameraParams forcedCam = autoCam;
    forcedCam.forcedLod = 2;
    const auto forcedRes = fx.render(path, cam, proj, lodItems, forcedCam);
    CHECK(forcedRes.stats.primaryLodCounts == std::array<std::uint32_t, 4>{0U, 0U, 6U, 0U});
    CHECK(forcedRes.stats.mainPassDrawCalls == 1U);
    CHECK(countBrightPixels(forcedRes.rgba) < countBrightPixels(autoRes.rgba));

    // 4. cullScreenHeight = 0.12 culls the 2 far entities (h = 0.09 < 0.12) cleanly!
    MeshLodGroup culledGroup = group;
    culledGroup.cullScreenHeight = 0.12f;
    slots.fill(kInvalidLodHysteresisSlot);
    for (auto& item : lodItems) item.lodGroup = &culledGroup;
    const auto culledRes = fx.render(path, cam, proj, lodItems, autoCam);
    CHECK(culledRes.stats.primaryDrawn == 4U);
    CHECK(culledRes.stats.primaryLodCulled == 2U);
    CHECK(culledRes.stats.primaryLodCounts == std::array<std::uint32_t, 4>{2U, 2U, 0U, 0U});
    CHECK(culledRes.stats.mainPassDrawCalls == 2U);
  }

  fx.shutdown();
}

TEST_CASE("Spec 0283: GPU-skinned MeshLodGroup swaps per-vertex skinBuffer while reusing one jointPaletteBuffer across LOD0 and LOD1",
          "[vulkan_backend][gpu][mesh_lod]") {
  LodGpuFixture fx;
  fx.init("Atlantis Skinned MeshLodGroup GPU Test");

  // LOD0 has 25 vertices (4x4 grid); LOD1 has 4 vertices (1x1 grid) with DIFFERENT vertex count & own skinBuffer!
  std::uint32_t v0Count = 0;
  std::uint32_t v1Count = 0;
  Mesh lod0Mesh = makeFrontGridMesh(*fx.device, 0.8f, 4U, &v0Count);
  Mesh lod1Mesh = makeFrontGridMesh(*fx.device, 0.8f, 1U, &v1Count);
  REQUIRE(v0Count == 25U);
  REQUIRE(v1Count == 4U);

  auto skin0 = makeConstantJointSkinBuffer(*fx.device, v0Count, /*jointIndex=*/1U);
  auto skin1 = makeConstantJointSkinBuffer(*fx.device, v1Count, /*jointIndex=*/1U);

  // Single shared jointPaletteBuffer with 2 joints: joint 0 = identity, joint 1 = translate +1.4 along +Y!
  auto palette = fx.device->createBuffer({.purpose = BufferPurpose::Storage, .sizeBytes = sizeof(SkinMatrix3x4) * 4U});
  REQUIRE(palette.isOk());
  auto* joints = static_cast<SkinMatrix3x4*>(palette.value()->mappedData());
  joints[0] = SkinMatrix3x4{};
  joints[1] = SkinMatrix3x4{.row0 = {1.0f, 0.0f, 0.0f, 0.0f},
                            .row1 = {0.0f, 1.0f, 0.0f, 1.4f},
                            .row2 = {0.0f, 0.0f, 1.0f, 0.0f}};

  MeshLodGroup skinnedGroup{};
  skinnedGroup.levelCount = 2;
  skinnedGroup.levels[0] = MeshLodLevel{.mesh = &lod0Mesh, .skinBuffer = skin0.get(), .minScreenHeight = 0.5f};
  skinnedGroup.levels[1] = MeshLodLevel{.mesh = &lod1Mesh, .skinBuffer = skin1.get(), .minScreenHeight = 0.0f};
  skinnedGroup.boundingRadiusOverride = 1.0f;

  const CameraRig cam = makeLookAt({0.0f, 0.5f, 5.5f}, {0.0f, 0.5f, 0.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.90f, 1.0f, 0.2f, 40.0f);

  std::vector<DrawItem> items{{
      .mesh = &lod0Mesh,
      .material = fx.opaqueMat.get(),
      .objectToWorld = makeTranslation(0.0f, 0.0f, 0.0f),
      .skinBuffer = skin0.get(),
      .skinJointPaletteOffset = 0U,
      .lodGroup = &skinnedGroup,
  }};

  const LodCameraParams forceLod0{.cameraWorldPosition = cam.position, .projectionYScale = std::fabs(proj[5]), .forcedLod = 0};
  const LodCameraParams forceLod1{.cameraWorldPosition = cam.position, .projectionYScale = std::fabs(proj[5]), .forcedLod = 1};

  for (const RenderPath path : {RenderPath::Forward, RenderPath::Deferred}) {
    const auto r0 = fx.render(path, cam, proj, items, forceLod0, palette.value().get());
    const auto r1 = fx.render(path, cam, proj, items, forceLod1, palette.value().get());

    CHECK(r0.stats.primaryLodCounts == std::array<std::uint32_t, 4>{1U, 0U, 0U, 0U});
    CHECK(r1.stats.primaryLodCounts == std::array<std::uint32_t, 4>{0U, 1U, 0U, 0U});

    // Both LOD0 (25 verts) and LOD1 (4 verts) cover identical [-0.8, +0.8] quad displaced by joint 1 (+1.4 Y):
    // pixels must be bright in the upper half (y < 128) and match closely with zero animation pop!
    const std::size_t bright0 = countBrightPixels(r0.rgba);
    const std::size_t bright1 = countBrightPixels(r1.rgba);
    CHECK(bright0 > 1500U);
    CHECK(bright1 > 1500U);
    CHECK(std::abs(static_cast<int>(bright0) - static_cast<int>(bright1)) <= 64);

    // Verify joint-1 +1.4 Y displacement actually occurred: upper half has almost all bright pixels vs lower half.
    std::size_t topBright = 0;
    std::size_t botBright = 0;
    for (std::uint32_t y = 0; y < LodGpuFixture::kExtent.height; ++y) {
      for (std::uint32_t x = 0; x < LodGpuFixture::kExtent.width; ++x) {
        const std::size_t off = (static_cast<std::size_t>(y) * LodGpuFixture::kExtent.width + x) * 4U;
        if (r1.rgba[off + 1] > 100) {
          if (y < LodGpuFixture::kExtent.height / 2U) ++topBright;
          else ++botBright;
        }
      }
    }
    CHECK(topBright > botBright * 3U);
  }

  fx.shutdown();
}
