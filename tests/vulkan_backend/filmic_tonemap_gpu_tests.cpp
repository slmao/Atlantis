// Spec 0342 / ADR 0376: headless real-GPU verification of filmic tone mapping (ACES Fitted, AgX),
// analytical color grading, ShadowGrade/Lens composition, and directional fog sun in-scattering under Fatal VVL.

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
using atlantis::renderer::RenderPath;
using atlantis::renderer::RenderPipelineShaderSet;
using atlantis::renderer::SceneRenderPipeline;
using atlantis::renderer::SceneRenderView;
using atlantis::renderer::ShaderPairBlob;
using atlantis::renderer::ToneMapOperator;
using atlantis::renderer::ViewColorGradingSettings;
using atlantis::renderer::ViewEffectsSettings;
using atlantis::rhi::AddressMode;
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

[[nodiscard]] Mesh createQuadMesh(Device& device, float halfX, float halfY, float z) {
  const std::array<PbrVertex, 4> verts = {{
      {{-halfX, -halfY, z}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{halfX, -halfY, z}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{halfX, halfY, z}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-halfX, halfY, z}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  }};
  const std::array<std::uint16_t, 6> idx = {0, 1, 2, 0, 2, 3};
  auto vb = device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(verts)});
  auto ib = device.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(idx)});
  REQUIRE(vb.isOk());
  REQUIRE(ib.isOk());
  std::memcpy(vb.value()->mappedData(), verts.data(), sizeof(verts));
  std::memcpy(ib.value()->mappedData(), idx.data(), sizeof(idx));
  return Mesh(std::move(vb.value()), std::move(ib.value()), 6u, std::array<float, 3>{0.0f, 0.0f, z},
              atlantis::renderer::MeshLocalBounds{{-halfX, -halfY, z - 0.1f}, {halfX, halfY, z + 0.1f}});
}

struct CameraUniformParams {
  CameraRig cam;
  std::array<float, 16> proj;
  std::array<float, 16> lightView;
  std::array<float, 16> lightProj;
  std::array<float, 3> sunDir;    // direction FROM sun TOWARD scene
  std::array<float, 3> sunColor;
  float sunIntensity = 1.0f;
  std::array<float, 3> fogColor{0.15f, 0.25f, 0.40f};
  float fogDensity = 0.0f;
  float fogHeight = 0.0f;
  float fogHeightFalloff = 0.0f;
  float fogMaxOpacity = 0.95f;
  float fogSunInscatter = 0.0f;
};

void writeCameraUniform(atlantis::rhi::Buffer& buf, const CameraUniformParams& p) {
  std::vector<std::byte> bytes(kCameraUniformBytes, std::byte{0});
  const auto writeAt = [&](std::size_t off, const void* src, std::size_t len) {
    std::memcpy(bytes.data() + off, src, len);
  };
  writeAt(0, p.cam.view.data(), 64);
  writeAt(64, p.proj.data(), 64);
  const std::uint32_t dirCount = 1u;
  writeAt(128, &dirCount, 4);
  const float dirLight[8] = {p.sunDir[0], p.sunDir[1], p.sunDir[2], 0.0f,
                             p.sunColor[0], p.sunColor[1], p.sunColor[2], p.sunIntensity};
  writeAt(144, dirLight, sizeof(dirLight));
  writeAt(2224, p.cam.position.data(), 12);
  writeAt(2384, p.lightView.data(), 64);
  writeAt(2448, p.lightProj.data(), 64);
  const float fog[8] = {p.fogColor[0], p.fogColor[1], p.fogColor[2], p.fogDensity,
                        p.fogHeight, p.fogHeightFalloff, p.fogMaxOpacity, p.fogSunInscatter};
  writeAt(2512, fog, sizeof(fog));
  std::memcpy(buf.mappedData(), bytes.data(), bytes.size());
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

}  // namespace

TEST_CASE("Spec 0343: Filmic tone mapping (ACES/AgX), color grading, and directional fog sun in-scattering",
          "[vulkan_backend][gpu][filmic_tonemap][spec0343]") {
  constexpr Extent2D kExtent{128, 128};

  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Filmic ToneMap GPU Test", .enableValidationLayers = true});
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
  pipeline.ensureLiveAttachments(view, kExtent, false, RenderPath::Deferred, true);
  auto offscreen = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreen.isOk());
  auto cameraBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(cameraBuf.isOk());
  auto matSampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
  REQUIRE(matSampler.isOk());

  const std::array<std::uint8_t, 4> greyPx{186, 186, 186, 255};
  const std::array<std::uint8_t, 4> warmPx{235, 110, 45, 255};
  const std::array<std::uint8_t, 4> normalPx{128, 128, 255, 255};
  const std::array<std::uint8_t, 4> whitePx{255, 255, 255, 255};
  auto greyTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, greyPx);
  auto warmTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, warmPx);
  auto flatNormalTex = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, normalPx);
  auto whiteTex = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, whitePx);

  const auto makeMat = [&](SampledTexture* albedo) {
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
    return std::make_unique<Material>(
        std::move(p.value()), MaterialPushConstantLayout::PbrDirectLit, albedo, matSampler.value().get(),
        std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.85f, MaterialEnvironmentBinding::None,
        flatNormalTex.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f, whiteTex.get());
  };
  auto greyMat = makeMat(greyTex.get());
  auto warmMat = makeMat(warmTex.get());
  Mesh quadMesh = createQuadMesh(*device, 12.0f, 12.0f, 0.0f);

  const CameraRig cam = makeLookAt({0.0f, 0.0f, 10.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.2f, 80.0f);
  const auto lightView = makeLookAt({0.0f, 0.0f, 12.0f}, {0.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}).view;
  const auto lightProj = makeOrtho(16.0f, 16.0f, 0.5f, 40.0f);
  auto lightSpaceBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = 128});
  REQUIRE(lightSpaceBuf.isOk());
  std::memcpy(lightSpaceBuf.value()->mappedData(), lightView.data(), 64);
  std::memcpy(static_cast<std::byte*>(lightSpaceBuf.value()->mappedData()) + 64, lightProj.data(), 64);

  const auto renderFrame = [&](Material* mat, const CameraUniformParams& camParams, const ViewEffectsSettings& fx) {
    writeCameraUniform(*cameraBuf.value(), camParams);
    std::vector<DrawItem> items{{.mesh = &quadMesh, .material = mat, .objectToWorld = makeIdentity()}};
    LiveViewPrepareInput prep{
        .extent = kExtent,
        .targetFormat = Format::Rgba8Unorm,
        .renderPathRequest = RenderPath::Deferred,
        .camera = {.view = camParams.cam.view,
                   .projection = camParams.proj,
                   .worldMatrix = camParams.cam.world,
                   .worldPosition = camParams.cam.position},
        .effects = fx,
        .hasDirectionalLight = true,
        .drawItems = items,
        .sceneGeneration = 1u,
        .cameraIdentity = 1u,
        .enableDeferredPath = true,
        .allowPlanar = false,
    };
    auto prepared = pipeline.prepareLiveView(view, prep);
    REQUIRE(prepared.deferredActive);
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    LiveViewRecordBindings bindings{
        .cameraUniformBuffer = *cameraBuf.value(),
        .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
        .drawItems = items,
        .shadowCasterDrawItems = {},
        .finalColorState = ResourceState::TransferSource,
        .exposureCompensationEv = 0.0f,
    };
    (void)pipeline.recordLiveView(view, prepared, *cmd.value(), *target.value(), bindings);
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    return readbackTarget(*device, *target.value(), kExtent);
  };

  CameraUniformParams baseCam{
      .cam = cam,
      .proj = proj,
      .lightView = lightView,
      .lightProj = lightProj,
      .sunDir = {0.0f, 0.0f, -1.0f},
      .sunColor = {1.0f, 1.0f, 1.0f},
      .sunIntensity = 8.0f,
  };

  // 1. Legacy Reinhard vs ACES Fitted vs AgX on bright HDR neutral surface.
  ViewEffectsSettings fxDefault{};
  const auto pxReinhard = samplePixel(renderFrame(greyMat.get(), baseCam, fxDefault), kExtent, 64, 64);

  ViewEffectsSettings fxAces{};
  fxAces.colorGrading.toneMapOperator = ToneMapOperator::AcesFitted;
  const auto pxAces = samplePixel(renderFrame(greyMat.get(), baseCam, fxAces), kExtent, 64, 64);

  ViewEffectsSettings fxAgx{};
  fxAgx.colorGrading.toneMapOperator = ToneMapOperator::AgX;
  fxAgx.colorGrading.agxPunchy = 0.45f;
  const auto pxAgx = samplePixel(renderFrame(greyMat.get(), baseCam, fxAgx), kExtent, 64, 64);

  // Under high HDR radiance (8.0), ACES rolls highlights brighter/crisper than Reinhard's flat shoulder.
  CHECK(pxReinhard[0] > 160);
  CHECK(pxAces[0] > pxReinhard[0] + 8);
  CHECK(pxAgx[0] > 140);

  // 2. White balance temperature warm vs cool on midtone neutral grey surface (below ACES shoulder desaturation).
  CameraUniformParams midCam = baseCam;
  midCam.sunIntensity = 2.2f;
  ViewEffectsSettings fxWarm = fxAces;
  fxWarm.colorGrading.temperature = 0.65f;
  const auto pxWarm = samplePixel(renderFrame(greyMat.get(), midCam, fxWarm), kExtent, 64, 64);

  ViewEffectsSettings fxCool = fxAces;
  fxCool.colorGrading.temperature = -0.65f;
  const auto pxCool = samplePixel(renderFrame(greyMat.get(), midCam, fxCool), kExtent, 64, 64);
  CHECK(static_cast<int>(pxWarm[0]) - static_cast<int>(pxWarm[2]) > 20);
  CHECK(static_cast<int>(pxCool[2]) - static_cast<int>(pxCool[0]) > 20);

  // 3. Saturation = 0 desaturates strongly colored warm surface to neutral grey.
  ViewEffectsSettings fxDesat = fxAces;
  fxDesat.colorGrading.saturation = 0.0f;
  const auto pxWarmOrig = samplePixel(renderFrame(warmMat.get(), baseCam, fxAces), kExtent, 64, 64);
  const auto pxWarmDesat = samplePixel(renderFrame(warmMat.get(), baseCam, fxDesat), kExtent, 64, 64);
  CHECK(static_cast<int>(pxWarmOrig[0]) - static_cast<int>(pxWarmOrig[2]) > 40);
  CHECK(std::abs(static_cast<int>(pxWarmDesat[0]) - static_cast<int>(pxWarmDesat[1])) <= 2);
  CHECK(std::abs(static_cast<int>(pxWarmDesat[1]) - static_cast<int>(pxWarmDesat[2])) <= 2);

  // 4. Composition with ShadowGrade + Lens vignette darkens corners cleanly with 0 VVL errors.
  ViewEffectsSettings fxComposed = fxAces;
  fxComposed.shadowGrade = {.strength = 0.35f, .lower = 0.02f, .upper = 0.45f};
  fxComposed.lens = {.vignetteIntensity = 0.65f, .vignetteSmoothness = 0.4f, .vignetteRoundness = 1.0f};
  const auto imgComposed = renderFrame(greyMat.get(), baseCam, fxComposed);
  const auto pxCenter = samplePixel(imgComposed, kExtent, 64, 64);
  const auto pxCorner = samplePixel(imgComposed, kExtent, 4, 4);
  CHECK(pxCenter[0] > pxCorner[0] + 25);

  // 5. Directional fog sun in-scattering: looking toward warm sun (+Z -> -Z matches -sunDir when sunDir = +Z).
  CameraUniformParams fogOffCam = baseCam;
  fogOffCam.sunDir = {0.0f, 0.0f, 1.0f};  // sun sits ahead at -Z so -sunDir == viewDir (0, 0, -1)
  fogOffCam.sunColor = {1.0f, 0.55f, 0.12f};
  fogOffCam.sunIntensity = 0.2f;
  fogOffCam.fogColor = {0.10f, 0.18f, 0.30f};
  fogOffCam.fogDensity = 0.18f;
  fogOffCam.fogMaxOpacity = 0.90f;
  fogOffCam.fogSunInscatter = 0.0f;

  CameraUniformParams fogSunwardCam = fogOffCam;
  fogSunwardCam.fogSunInscatter = 1.25f;

  CameraUniformParams fogAntiSunCam = fogSunwardCam;
  fogAntiSunCam.sunDir = {0.0f, 0.0f, -1.0f};  // sun behind camera -> cosTheta == 0

  const auto pxFogBase = samplePixel(renderFrame(greyMat.get(), fogOffCam, fxDefault), kExtent, 64, 64);
  const auto pxFogSunward = samplePixel(renderFrame(greyMat.get(), fogSunwardCam, fxDefault), kExtent, 64, 64);
  const auto pxFogAntiSun = samplePixel(renderFrame(greyMat.get(), fogAntiSunCam, fxDefault), kExtent, 64, 64);
  CHECK(pxFogSunward[0] > pxFogBase[0] + 35);
  CHECK(pxFogSunward[0] > pxFogAntiSun[0] + 30);

  view.retire();
  pipeline.shutdown();
  REQUIRE(device->waitIdle().isOk());
}
