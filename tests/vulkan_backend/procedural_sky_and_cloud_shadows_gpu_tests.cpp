// Spec 0356 / ADR 0390: headless real-GPU verification of Procedural Physical Sky Atmosphere
// and Lockstep Drifting Cloud Shadows under Fatal VVL across both Deferred and Forward paths.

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
using atlantis::renderer::ViewEffectsSettings;
using atlantis::rhi::AddressMode;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::DepthFormat;
using atlantis::rhi::Device;
using atlantis::rhi::Extent2D;
using atlantis::rhi::Filter;
using atlantis::rhi::Format;
using atlantis::rhi::HdrFormat;
using atlantis::rhi::ResourceState;
using atlantis::rhi::SampledTexture;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::VertexAttributeFormat;
using atlantis::rhi::VertexInputLayout;
using atlantis::shader_system::loadShaderManifest;
using atlantis::shader_system::ShaderManifest;

constexpr std::size_t kCameraUniformSkyOffset = 14704;
constexpr std::size_t kCameraUniformBytes = 14816;

struct SkyAtmosphereGpu {
  float skyParams0[4] = {0.0f, 2.5f, 1.0f, 1.0f};
  float skyParams1[4] = {0.76f, 0.0f, 0.9999f, 1.0f};
  float skyParams2[4] = {1.0f, 1.0f, 1.0f, 0.18f};
  float skyParams3[4] = {0.82f, 0.88f, 0.96f, 0.0f};
  float skyParams4[4] = {0.14f, 0.15f, 0.13f, 0.0f};
  float cloudParams0[4] = {0.0f, 0.0f, 180.0f, 2.0f};
  float cloudParams1[4] = {0.0f, 0.0f, 450.0f, 0.0f};
};
static_assert(sizeof(SkyAtmosphereGpu) == 112);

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

void writeCameraUniform(atlantis::rhi::Buffer& buf, atlantis::rhi::Buffer& shadowBuf, const CameraRig& cam,
                        const std::array<float, 16>& proj, const std::array<float, 16>& lightView,
                        const std::array<float, 16>& lightProj, std::array<float, 3> sunDir,
                        std::array<float, 3> sunColor, float sunIntensity, const SkyAtmosphereGpu& sky) {
  std::vector<std::byte> bytes(kCameraUniformBytes, std::byte{0});
  const auto writeAt = [&](std::size_t off, const void* src, std::size_t len) {
    std::memcpy(bytes.data() + off, src, len);
  };
  writeAt(0, cam.view.data(), 64);
  writeAt(64, proj.data(), 64);
  const std::uint32_t dirCount = 1u;
  writeAt(128, &dirCount, 4);
  const float dirLight[8] = {sunDir[0], sunDir[1], sunDir[2], 0.0f,
                             sunColor[0], sunColor[1], sunColor[2], sunIntensity};
  writeAt(144, dirLight, sizeof(dirLight));
  writeAt(2224, cam.position.data(), 12);
  writeAt(2384, lightView.data(), 64);
  writeAt(2448, lightProj.data(), 64);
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

TEST_CASE("Spec 0356: Procedural physical sky (Deferred + Forward) & lockstep drifting cloud shadows under Fatal VVL",
          "[vulkan_backend][gpu][procedural_sky][spec0356]") {
  constexpr Extent2D kExtent{128, 128};

  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Procedural Sky & Cloud Shadows GPU Test", .enableValidationLayers = true});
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
  auto whiteSrgb = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, whitePx);
  auto flatNormal = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, flatNormalPx);
  auto linearSamplerRes = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(linearSamplerRes.isOk());

  const auto pbrVs = readSpirv(*manifest.resolveVertexSpirv("pbr_direct_lit_normal_map"));
  const auto pbrFs = readSpirv(*manifest.resolveFragmentSpirv("pbr_direct_lit_normal_map"));
  const auto makeGroundMaterial = [&]() -> Material {
    auto groundPipeRes = device->createPipeline({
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
    });
    REQUIRE(groundPipeRes.isOk());
    return Material(std::move(groundPipeRes.value()), MaterialPushConstantLayout::PbrDirectLit, whiteSrgb.get(),
                    linearSamplerRes.value().get(), std::array<float, 4>{0.82f, 0.82f, 0.82f, 1.0f}, 0.0f, 0.90f,
                    MaterialEnvironmentBinding::None, flatNormal.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0},
                    0.0f, 0.0f, 0.0f, std::array<float, 3>{0, 0, 0}, MaterialAlphaMode::Opaque, 0.0f,
                    whiteSrgb.get(), nullptr, nullptr, false);
  };
  Material groundMat = makeGroundMaterial();
  Material forwardGroundMat = makeGroundMaterial();
  Mesh groundMesh = createHorizontalQuad(*device, -60.0f, 60.0f, -80.0f, 40.0f, 0.0f);

  auto cameraBufRes = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(cameraBufRes.isOk());

  const auto proj = makePerspective(1.05f, 1.0f, 0.2f, 200.0f);
  const auto lightProj = makeOrtho(50.0f, 50.0f, 0.5f, 120.0f);

  const auto renderFrame = [&](SceneRenderView& view, bool deferred, const CameraRig& cam,
                               std::array<float, 3> sunDir, std::array<float, 3> sunColor, float sunIntensity,
                               const SkyAtmosphereGpu& sky, bool includeGround) -> std::vector<std::uint8_t> {
    pipeline.ensureLiveAttachments(view, kExtent, false, deferred ? RenderPath::Deferred : RenderPath::Forward,
                                   deferred);
    const auto lightView =
        makeLookAt({-sunDir[0] * 40.0f, -sunDir[1] * 40.0f, -sunDir[2] * 40.0f}, {0.0f, 0.0f, -15.0f},
                   {0.0f, 0.0f, 1.0f}).view;
    writeCameraUniform(*cameraBufRes.value(), pipeline.shadowLightSpaceBuffer(), cam, proj, lightView, lightProj,
                       sunDir, sunColor, sunIntensity, sky);

    std::vector<DrawItem> items;
    if (includeGround) {
      DrawItem d{};
      d.mesh = &groundMesh;
      d.material = deferred ? &groundMat : &forwardGroundMat;
      d.objectToWorld = makeIdentity();
      items.push_back(d);
    }

    ViewEffectsSettings effects{};
    LiveViewPrepareInput prepIn{
        .extent = kExtent,
        .targetFormat = Format::Rgba8Unorm,
        .renderPathRequest = deferred ? RenderPath::Deferred : RenderPath::Forward,
        .camera = {cam.view, proj, cam.world, cam.position},
        .effects = effects,
        .hasEnvironment = false,
        .hasDirectionalLight = true,
        .drawItems = items,
        .sceneGeneration = 1u,
        .cameraIdentity = 1u,
        .enableDeferredPath = deferred,
        .allowPlanar = false,
    };
    const auto prepared = pipeline.prepareLiveView(view, prepIn);
    REQUIRE_FALSE(prepared.fatalMaterialRestoreFailure);
    REQUIRE(prepared.deferredActive == deferred);

    auto targetRes = offscreenRes.value()->acquireTarget();
    REQUIRE(targetRes.isOk());
    auto cmdRes = device->createCommandList();
    REQUIRE(cmdRes.isOk());

    static_cast<void>(pipeline.recordLiveView(
        view, prepared, *cmdRes.value(), *targetRes.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *cameraBufRes.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = items,
            .shadowCasterDrawItems = {},
            .finalColorState = ResourceState::TransferSource,
            .useProceduralSky = sky.skyParams0[0] > 0.5f,
        }));
    REQUIRE(device->submit(std::move(cmdRes.value()), *targetRes.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    pipeline.commitLiveView(view, prepared, true);
    return readbackTarget(*device, *targetRes.value(), kExtent);
  };

  // --- 1. Sky Dome Verification (Deferred & Forward) ---
  // Camera looking slightly upward along -Z toward sun at elevation ~14 deg so sun disk sits near image center.
  const CameraRig skyCam = makeLookAt({0.0f, 1.8f, 0.0f}, {0.0f, 4.3f, -10.0f}, {0.0f, 1.0f, 0.0f});
  const float sunLen = std::sqrt(0.24f * 0.24f + 0.97f * 0.97f);
  const std::array<float, 3> skySunDir = {0.0f, -0.24f / sunLen, 0.97f / sunLen};  // travel dir (+Z, -Y) => toSun = (0, +0.24, -0.97)
  const std::array<float, 3> clearSunCol = {1.0f, 0.95f, 0.88f};

  SkyAtmosphereGpu skyOff{};
  SkyAtmosphereGpu skyClear{};
  skyClear.skyParams0[0] = 1.0f;
  skyClear.skyParams0[1] = 2.4f;
  skyClear.skyParams0[2] = 1.05f;
  skyClear.skyParams0[3] = 0.95f;
  skyClear.skyParams1[0] = 0.78f;
  skyClear.skyParams1[1] = 28.0f;
  skyClear.skyParams1[2] = std::cos(2.0f * 3.14159265f / 180.0f);  // 2 deg radius for crisp pixel hit at 128x128
  skyClear.skyParams1[3] = 1.05f;
  skyClear.skyParams2[0] = 0.85f;
  skyClear.skyParams2[1] = 0.94f;
  skyClear.skyParams2[2] = 1.08f;
  skyClear.skyParams3[0] = 0.88f;
  skyClear.skyParams3[1] = 0.92f;
  skyClear.skyParams3[2] = 0.98f;

  SkyAtmosphereGpu skyStorm = skyClear;
  skyStorm.skyParams0[1] = 5.5f;
  skyStorm.skyParams0[2] = 0.48f;
  skyStorm.skyParams0[3] = 0.55f;
  skyStorm.skyParams1[1] = 2.0f;
  skyStorm.skyParams1[3] = 0.80f;
  skyStorm.skyParams2[0] = 0.40f;
  skyStorm.skyParams2[1] = 0.46f;
  skyStorm.skyParams2[2] = 0.54f;
  skyStorm.skyParams3[0] = 0.48f;
  skyStorm.skyParams3[1] = 0.52f;
  skyStorm.skyParams3[2] = 0.56f;
  skyStorm.skyParams3[3] = 0.94f;
  skyStorm.cloudParams0[0] = 0.86f;
  skyStorm.cloudParams0[2] = 160.0f;

  {
    SceneRenderView deferredView{};
    const auto offPx = renderFrame(deferredView, true, skyCam, skySunDir, clearSunCol, 3.0f, skyOff, true);
    const auto clearPx = renderFrame(deferredView, true, skyCam, skySunDir, clearSunCol, 3.0f, skyClear, true);
    const auto stormPx = renderFrame(deferredView, true, skyCam, skySunDir, {0.6f, 0.65f, 0.72f}, 1.2f, skyStorm, true);

    const auto offTop = averageRgb(offPx, kExtent, 44, 8, 84, 24);
    const auto clearZenith = averageRgb(clearPx, kExtent, 44, 8, 84, 24);
    const auto clearSunSpot = averageRgb(clearPx, kExtent, 60, 60, 68, 68);
    const auto stormZenith = averageRgb(stormPx, kExtent, 44, 8, 84, 24);
    const auto stormSunSpot = averageRgb(stormPx, kExtent, 60, 60, 68, 68);

    // Off stays dark baseline; ClearDay produces blue Rayleigh zenith & bright solar disk.
    CHECK(offTop[2] < 80.0f);
    CHECK(clearZenith[2] > clearZenith[0] + 25.0f);
    CHECK(clearZenith[2] > offTop[2] + 60.0f);
    CHECK(clearSunSpot[0] > clearZenith[0] + 80.0f);

    // StormOvercast reduces blue chroma and heavily attenuates the sun disk vs ClearDay.
    CHECK((stormZenith[2] - stormZenith[0]) < (clearZenith[2] - clearZenith[0]) - 15.0f);
    CHECK(stormSunSpot[0] < clearSunSpot[0] - 40.0f);

    // --- 2. Forward / Android Procedural Sky (`sky/procedural_sky`, 0 texture bindings) ---
    SceneRenderView forwardView{};
    const auto fwdClearPx = renderFrame(forwardView, false, skyCam, skySunDir, clearSunCol, 3.0f, skyClear, true);
    const auto fwdZenith = averageRgb(fwdClearPx, kExtent, 44, 8, 84, 24);
    const auto fwdSunSpot = averageRgb(fwdClearPx, kExtent, 60, 60, 68, 68);
    CHECK(fwdZenith[2] > fwdZenith[0] + 25.0f);
    CHECK(fwdSunSpot[0] > fwdZenith[0] + 80.0f);
    CHECK(std::abs(fwdZenith[2] - clearZenith[2]) <= 4.0f);
    pipeline.retireView(forwardView);

    // --- 3. Lockstep Drifting Ground Cloud Shadows (zero shadow casters needed) ---
    const CameraRig groundCam = makeLookAt({0.0f, 22.0f, 20.0f}, {0.0f, 0.0f, -20.0f}, {0.0f, 1.0f, 0.0f});
    const float gLen = std::sqrt(0.25f * 0.25f + 0.85f * 0.85f + 0.46f * 0.46f);
    const std::array<float, 3> groundSunDir = {0.25f / gLen, -0.85f / gLen, -0.46f / gLen};

    const auto groundOffA = renderFrame(deferredView, true, groundCam, groundSunDir, clearSunCol, 3.0f, skyOff, true);

    SkyAtmosphereGpu cloudShadow = skyClear;
    cloudShadow.cloudParams0[0] = 0.56f;   // coverage
    cloudShadow.cloudParams0[1] = 0.72f;   // shadowStrength
    cloudShadow.cloudParams0[2] = 18.0f;   // scaleMeters (multiple cloud patches visible across quad)
    cloudShadow.cloudParams0[3] = 3.5f;    // sharpness
    cloudShadow.cloudParams1[2] = 45.0f;   // altitudeMeters
    const auto groundCloud0 = renderFrame(deferredView, true, groundCam, groundSunDir, clearSunCol, 3.0f, cloudShadow, true);

    cloudShadow.cloudParams1[0] = 9.5f;    // drift wind X
    cloudShadow.cloudParams1[1] = -6.2f;   // drift wind Z
    const auto groundCloud1 = renderFrame(deferredView, true, groundCam, groundSunDir, clearSunCol, 3.0f, cloudShadow, true);

    const auto groundOffB = renderFrame(deferredView, true, groundCam, groundSunDir, clearSunCol, 3.0f, skyOff, true);

    // Measure ground spatial contrast (rows 48..116 lie cleanly on the flat ground quad).
    std::uint8_t minLumaOff = 255, maxLumaOff = 0;
    std::uint8_t minLumaCloud = 255, maxLumaCloud = 0;
    double driftAbsDiffSum = 0.0;
    std::uint32_t groundPixels = 0u;
    for (std::uint32_t y = 52; y < 116; ++y) {
      for (std::uint32_t x = 16; x < 112; ++x) {
        const std::size_t off = (static_cast<std::size_t>(y) * kExtent.width + x) * 4U;
        const std::uint8_t lOff = groundOffA[off + 1];
        const std::uint8_t lC0 = groundCloud0[off + 1];
        const std::uint8_t lC1 = groundCloud1[off + 1];
        minLumaOff = std::min(minLumaOff, lOff);
        maxLumaOff = std::max(maxLumaOff, lOff);
        minLumaCloud = std::min(minLumaCloud, lC0);
        maxLumaCloud = std::max(maxLumaCloud, lC0);
        driftAbsDiffSum += std::abs(static_cast<int>(lC1) - static_cast<int>(lC0));
        ++groundPixels;
      }
    }
    const double meanDriftDiff = driftAbsDiffSum / static_cast<double>(groundPixels);
    // Flat uniformly lit ground when off; crisp sunlit vs cloud-shadowed patches when enabled; drifts with wind.
    CHECK(static_cast<int>(maxLumaOff) - static_cast<int>(minLumaOff) <= 6);
    CHECK(static_cast<int>(maxLumaCloud) - static_cast<int>(minLumaCloud) >= 35);
    CHECK(meanDriftDiff >= 6.0);
    // Clearing SkyAtmosphere restores exact bit-identical pixels to the initial Off baseline.
    CHECK(groundOffA == groundOffB);

    pipeline.retireView(deferredView);
  }

  pipeline.shutdown();
}
