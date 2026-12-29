// Spec 0341 / ADR 0375: headless real-GPU Fatal-VVL verification of compute-culled
// procedural multi-blade foliage scatter (Deferred class 6.0 + wind + distance cull + Forward).

#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/scene_render_pipeline.h>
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
#include <string>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using atlantis::renderer::DeferredFoliageScatterInput;
using atlantis::renderer::DrawItem;
using atlantis::renderer::FoliageDrawIndexedIndirectCommand;
using atlantis::renderer::FoliageFieldUniformGpu;
using atlantis::renderer::FoliageInstanceGpu;
using atlantis::renderer::FoliageScatterPushConstants;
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
using atlantis::rhi::AddressMode;
using atlantis::rhi::Buffer;
using atlantis::rhi::BufferMemoryUsage;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::ColorAttachmentLayout;
using atlantis::rhi::ComputeBindingDesc;
using atlantis::rhi::ComputeDescriptorType;
using atlantis::rhi::CullMode;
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

struct GroundVertex {
  float pos[3];
  float uv[2];
  float normal[3];
};
static_assert(sizeof(GroundVertex) == 32);

struct TuftVertex {
  float pos[3];
  float uv[2];
  float normal[3];
};
static_assert(sizeof(TuftVertex) == 32);

[[nodiscard]] VertexInputLayout pbrVertexLayout() {
  return {sizeof(GroundVertex),
          {{0, 0, VertexAttributeFormat::Float3},
           {1, 12, VertexAttributeFormat::Float2},
           {2, 20, VertexAttributeFormat::Float3}}};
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
      .view = {s[0], u[0], -f[0], 0.0f, s[1], u[1], -f[1], 0.0f, s[2], u[2], -f[2], 0.0f, -dot(s, eye), -dot(u, eye),
               dot(f, eye), 1.0f},
      .world = {s[0], s[1], s[2], 0.0f, u[0], u[1], u[2], 0.0f, -f[0], -f[1], -f[2], 0.0f, eye[0], eye[1], eye[2],
                1.0f},
      .position = eye,
  };
}

[[nodiscard]] std::unique_ptr<SampledTexture> uploadTex(Device& device, SampledTextureFormat fmt, Extent2D ext,
                                                        std::span<const std::uint8_t> rgba,
                                                        ResourceState finalState) {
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
                                    .finalState = finalState}},
                                  *cmd.value());
  REQUIRE(device.submit(std::move(cmd.value()), *acquired.value()).isOk());
  REQUIRE(device.waitIdle().isOk());
  return std::move(tex.value());
}

void writeCameraUniform(Buffer& cameraBuf, Buffer& shadowLightBuf, const CameraRig& cam,
                        const std::array<float, 16>& proj, const std::array<float, 16>& lightView,
                        const std::array<float, 16>& lightProj, float windStrength, float windTime) {
  std::memset(cameraBuf.mappedData(), 0, cameraBuf.sizeBytes());
  auto* dst = static_cast<std::uint8_t*>(cameraBuf.mappedData());
  std::memcpy(dst + 0, cam.view.data(), 64);
  std::memcpy(dst + 64, proj.data(), 64);
  const std::uint32_t dirCount = 1;
  std::memcpy(dst + 128, &dirCount, 4);
  const std::array<float, 8> dirLight{0.25f, -0.92f, 0.28f, 0.0f, 1.0f, 0.96f, 0.88f, 3.0f};
  std::memcpy(dst + 144, dirLight.data(), sizeof(dirLight));
  std::memcpy(dst + 2224, cam.position.data(), sizeof(cam.position));
  const std::array<float, 4> sh0{0.7f, 0.7f, 0.7f, 1.0f};
  std::memcpy(dst + 2240, sh0.data(), sizeof(sh0));
  std::memcpy(dst + 2384, lightView.data(), 64);
  std::memcpy(dst + 2448, lightProj.data(), 64);
  const std::array<float, 4> windDirStrTime{1.0f, 0.2f, windStrength, windTime};
  const std::array<float, 4> windParams{2.2f, 0.4f, 0.25f, 1.2f};
  std::memcpy(dst + 14672, windDirStrTime.data(), sizeof(windDirStrTime));
  std::memcpy(dst + 14688, windParams.data(), sizeof(windParams));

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

struct RgbStats {
  double r = 0.0;
  double g = 0.0;
  double b = 0.0;
};

[[nodiscard]] RgbStats centerRoiMean(const std::vector<std::uint8_t>& rgba, Extent2D ext) {
  double sr = 0.0, sg = 0.0, sb = 0.0;
  std::size_t count = 0;
  for (std::uint32_t y = ext.height / 4; y < (ext.height * 3) / 4; ++y) {
    for (std::uint32_t x = ext.width / 4; x < (ext.width * 3) / 4; ++x) {
      const std::size_t off = (static_cast<std::size_t>(y) * ext.width + x) * 4U;
      sr += rgba[off + 0];
      sg += rgba[off + 1];
      sb += rgba[off + 2];
      ++count;
    }
  }
  return {sr / count, sg / count, sb / count};
}

}  // namespace

TEST_CASE("Spec 0341: GPU-instanced foliage scatter renders Deferred class 6.0 tufts, wind sway, distance cull, and Forward fallback",
          "[vulkan_backend][gpu][foliage_scatter][spec0341]") {
  constexpr Extent2D kExtent{256, 256};

  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Foliage Scatter GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceRes.isOk());
  std::unique_ptr<Device> device = std::move(deviceRes.value());
  REQUIRE(device->computeCapabilities().supported);

  RenderPipelineShaderSet shaders{};
  for (const auto& entry : manifest.entries) {
    shaders.artifacts[entry.id] = {manifest.rootDirectory / entry.vertexSpirv,
                                   manifest.rootDirectory / entry.fragmentSpirv};
  }
  const auto loadPair = [&](const char* id, const VertexInputLayout& layout) -> ShaderPairBlob {
    return {layout, readSpirv(*manifest.resolveVertexSpirv(id)), readSpirv(*manifest.resolveFragmentSpirv(id))};
  };
  const VertexInputLayout posOnly{sizeof(GroundVertex), {{0, 0, VertexAttributeFormat::Float3}}};
  const VertexInputLayout posUv{sizeof(GroundVertex),
                                {{0, 0, VertexAttributeFormat::Float3}, {1, 12, VertexAttributeFormat::Float2}}};
  const VertexInputLayout fsLayout{sizeof(float) * 2, {{0, 0, VertexAttributeFormat::Float2}}};
  shaders.pbrDirectLit = loadPair("pbr_direct_lit", pbrVertexLayout());
  shaders.unlitTextured = loadPair("textured_quad", posUv);
  shaders.shadowCast = loadPair("shadow_cast", posOnly);
  shaders.outputTransformUnorm = loadPair("output_transform_unorm", fsLayout);
  shaders.outputTransformSrgb = loadPair("output_transform_srgb", fsLayout);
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
  auto sampler = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(sampler.isOk());

  // Dark neutral grey ground plane.
  const std::array<GroundVertex, 4> gVerts{{
      {{-20.0f, 0.0f, 20.0f}, {0.0f, 1.0f}, {0.0f, 1.0f, 0.0f}},
      {{20.0f, 0.0f, 20.0f}, {1.0f, 1.0f}, {0.0f, 1.0f, 0.0f}},
      {{20.0f, 0.0f, -20.0f}, {1.0f, 0.0f}, {0.0f, 1.0f, 0.0f}},
      {{-20.0f, 0.0f, -20.0f}, {0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}},
  }};
  const std::array<std::uint16_t, 6> gIdx{0, 1, 2, 0, 2, 3};
  auto gVb = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(gVerts)});
  auto gIb = device->createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(gIdx), .indexType = IndexType::Uint16});
  REQUIRE(gVb.isOk());
  REQUIRE(gIb.isOk());
  std::memcpy(gVb.value()->mappedData(), gVerts.data(), sizeof(gVerts));
  std::memcpy(gIb.value()->mappedData(), gIdx.data(), sizeof(gIdx));
  Mesh groundMesh(std::move(gVb.value()), std::move(gIb.value()), 6u, {0.0f, 0.0f, 0.0f},
                  atlantis::renderer::MeshLocalBounds{{-20.0f, -0.1f, -20.0f}, {20.0f, 0.1f, 20.0f}});

  const std::array<std::uint8_t, 16> greyPixels{70, 70, 70, 255, 70, 70, 70, 255, 70, 70, 70, 255, 70, 70, 70, 255};
  auto greyTex = uploadTex(*device, SampledTextureFormat::Rgba8Srgb, {2, 2}, greyPixels, ResourceState::ShaderRead);
  auto gPipe = device->createPipeline({
      .vertexShader = {pipeline.shaders().pbrDirectLit.vertexSpirv.data(),
                       pipeline.shaders().pbrDirectLit.vertexSpirv.size()},
      .fragmentShader = {pipeline.shaders().pbrDirectLit.fragmentSpirv.data(),
                         pipeline.shaders().pbrDirectLit.fragmentSpirv.size()},
      .vertexInputLayout = pbrVertexLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = 128u,
      .sampledTextureBindingCount = 3u,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .depthTestEnabled = true,
      .cullMode = CullMode::None,
  });
  REQUIRE(gPipe.isOk());
  Material groundMat(std::move(gPipe.value()), MaterialPushConstantLayout::PbrDirectLit, greyTex.get(),
                     sampler.value().get(), {1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.9f, MaterialEnvironmentBinding::None,
                     nullptr, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f},
                     MaterialAlphaMode::Opaque, 0.0f, greyTex.get());

  // Build Spec 0341 compute + Deferred + Forward foliage pipelines and static 5-blade tuft VB/IB.
  const auto cullSpv = readSpirv(*manifest.resolveComputeSpirv("foliage_scatter/cull"));
  const auto vertSpv = readSpirv(*manifest.resolveVertexSpirv("foliage_scatter/deferred"));
  const auto defFragSpv = readSpirv(*manifest.resolveFragmentSpirv("foliage_scatter/deferred"));
  const auto fwdFragSpv = readSpirv(*manifest.resolveFragmentSpirv("foliage_scatter/forward"));
  const std::array<ComputeBindingDesc, 6> cullBindings{{
      {0u, ComputeDescriptorType::UniformBuffer},
      {1u, ComputeDescriptorType::SampledTexture},
      {2u, ComputeDescriptorType::SampledTexture},
      {3u, ComputeDescriptorType::SampledTexture},
      {4u, ComputeDescriptorType::StorageBuffer},
      {5u, ComputeDescriptorType::StorageBuffer},
  }};
  auto cullPipe = device->createComputePipeline(
      {.computeShader = {cullSpv.data(), cullSpv.size()}, .bindings = cullBindings, .pushConstantSizeBytes = 0u});
  REQUIRE(cullPipe.isOk());
  auto defFoliagePipe = device->createPipeline({
      .vertexShader = {vertSpv.data(), vertSpv.size()},
      .fragmentShader = {defFragSpv.data(), defFragSpv.size()},
      .vertexInputLayout = pbrVertexLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(FoliageScatterPushConstants),
      .sampledTextureBindingCount = 0u,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .depthTestEnabled = true,
      .cullMode = CullMode::None,
      .colorAttachmentLayout = ColorAttachmentLayout::ThreeHdr,
      .hasVertexStorageBuffer = true,
  });
  auto fwdFoliagePipe = device->createPipeline({
      .vertexShader = {vertSpv.data(), vertSpv.size()},
      .fragmentShader = {fwdFragSpv.data(), fwdFragSpv.size()},
      .vertexInputLayout = pbrVertexLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(FoliageScatterPushConstants),
      .sampledTextureBindingCount = 0u,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .depthTestEnabled = true,
      .cullMode = CullMode::None,
      .colorAttachmentLayout = ColorAttachmentLayout::Default,
      .hasVertexStorageBuffer = true,
  });
  REQUIRE(defFoliagePipe.isOk());
  REQUIRE(fwdFoliagePipe.isOk());

  // Simple 3-blade tuft (9 verts, 9 indices) for the GPU test.
  const std::array<TuftVertex, 9> tuftVerts{{
      {{-0.35f, 0.0f, 0.0f}, {0.0f, 0.0f}, {0.0f, 0.9f, 0.4f}},
      {{0.35f, 0.0f, 0.0f}, {1.0f, 0.0f}, {0.0f, 0.9f, 0.4f}},
      {{0.0f, 1.0f, 0.0f}, {0.5f, 1.0f}, {0.0f, 0.9f, 0.4f}},
      {{0.0f, 0.0f, -0.35f}, {0.0f, 0.0f}, {0.4f, 0.9f, 0.0f}},
      {{0.0f, 0.0f, 0.35f}, {1.0f, 0.0f}, {0.4f, 0.9f, 0.0f}},
      {{0.0f, 1.0f, 0.0f}, {0.5f, 1.0f}, {0.4f, 0.9f, 0.0f}},
      {{-0.25f, 0.0f, -0.25f}, {0.0f, 0.0f}, {0.3f, 0.9f, -0.3f}},
      {{0.25f, 0.0f, 0.25f}, {1.0f, 0.0f}, {0.3f, 0.9f, -0.3f}},
      {{0.0f, 1.0f, 0.0f}, {0.5f, 1.0f}, {0.3f, 0.9f, -0.3f}},
  }};
  const std::array<std::uint16_t, 9> tuftIdx{0, 1, 2, 3, 4, 5, 6, 7, 8};
  auto tVb = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(tuftVerts)});
  auto tIb = device->createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(tuftIdx), .indexType = IndexType::Uint16});
  auto fieldUbo = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = sizeof(FoliageFieldUniformGpu)});
  auto instSsbo = device->createBuffer({.purpose = BufferPurpose::IndirectStorage,
                                        .sizeBytes = 8192u * sizeof(FoliageInstanceGpu),
                                        .memoryUsage = BufferMemoryUsage::DeviceLocal});
  auto indBuf = device->createBuffer({.purpose = BufferPurpose::IndirectStorage,
                                      .sizeBytes = sizeof(FoliageDrawIndexedIndirectCommand),
                                      .memoryUsage = BufferMemoryUsage::DeviceLocal});
  REQUIRE(tVb.isOk());
  REQUIRE(tIb.isOk());
  REQUIRE(fieldUbo.isOk());
  REQUIRE(instSsbo.isOk());
  REQUIRE(indBuf.isOk());
  std::memcpy(tVb.value()->mappedData(), tuftVerts.data(), sizeof(tuftVerts));
  std::memcpy(tIb.value()->mappedData(), tuftIdx.data(), sizeof(tuftIdx));

  // Height = 0.0 (encoded mid-range in [-2, 2]: 32768 -> R=128, G=0, A=255), dense green species 0.
  std::vector<std::uint8_t> heightMask(4u * 4u * 4u);
  std::vector<std::uint8_t> density(4u * 4u * 4u);
  std::vector<std::uint8_t> groundAlb(4u * 4u * 4u);
  for (std::size_t i = 0; i < 16; ++i) {
    heightMask[i * 4 + 0] = 128u;
    heightMask[i * 4 + 1] = 0u;
    heightMask[i * 4 + 2] = 0u;
    heightMask[i * 4 + 3] = 255u;
    density[i * 4 + 0] = 255u;
    density[i * 4 + 1] = 0u;
    density[i * 4 + 2] = 0u;
    density[i * 4 + 3] = 0u;
    groundAlb[i * 4 + 0] = 55u;
    groundAlb[i * 4 + 1] = 95u;
    groundAlb[i * 4 + 2] = 45u;
    groundAlb[i * 4 + 3] = 255u;
  }
  auto hTex = uploadTex(*device, SampledTextureFormat::Rgba8Unorm, {4, 4}, heightMask, ResourceState::ComputeShaderSampledRead);
  auto dTex = uploadTex(*device, SampledTextureFormat::Rgba8Unorm, {4, 4}, density, ResourceState::ComputeShaderSampledRead);
  auto aTex = uploadTex(*device, SampledTextureFormat::Rgba8Srgb, {4, 4}, groundAlb, ResourceState::ComputeShaderSampledRead);

  const CameraRig cam = makeLookAt({0.0f, 6.5f, 10.0f}, {0.0f, 0.4f, 0.0f}, {0.0f, 1.0f, 0.0f});
  const auto proj = makePerspective(0.85f, 1.0f, 0.1f, 80.0f);
  const auto lightRig = makeLookAt({0.0f, 15.0f, 0.1f}, {0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, -1.0f});
  const auto lightProj = makeOrtho(20.0f, 20.0f, 1.0f, 40.0f);

  std::array<DrawItem, 1> items{DrawItem{&groundMesh, &groundMat, makeIdentity()}};
  std::uint64_t sceneGen = 1;

  const auto renderFrame = [&](RenderPath path, bool withFoliage, float maxDist, float windStrength, float windTime,
                               std::uint32_t& outDraws) -> std::vector<std::uint8_t> {
    writeCameraUniform(*cameraBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, proj, lightRig.view, lightProj,
                       windStrength, windTime);
    if (withFoliage) {
      FoliageFieldUniformGpu ubo{};
      ubo.viewProj = atlantis::renderer::cameraViewProjection(cam.view, proj);
      ubo.boundsMinMaxXZ = {-18.0f, -18.0f, 18.0f, 18.0f};
      ubo.heightAndGrid = {-2.0f, 2.0f, 0.45f, 32.0f};
      ubo.cameraAndOriginX = {cam.position[0], cam.position[1], cam.position[2], -32.0f};
      ubo.originZAndLimits = {-32.0f, 8192.0f, 1.0f, 9.0f};
      ubo.extraParams = {42.0f, 0.0f, 0.0f, 0.0f};
      ubo.species[0].sizeAndFade = {0.95f, 0.90f, 1.45f, maxDist * 0.7f};
      ubo.species[0].rangeAndWind = {maxDist, 0.85f, 0.15f, 1.0f};
      ubo.species[0].baseColorAndStyle = {0.05f, 0.45f, 0.04f, 0.0f};
      ubo.species[0].tipColorAndRoughness = {0.10f, 0.85f, 0.08f, 0.65f};
      std::memcpy(fieldUbo.value()->mappedData(), &ubo, sizeof(ubo));
    }

    DeferredFoliageScatterInput scatterInput{
        .cullPipeline = *cullPipe.value(),
        .deferredPipeline = *defFoliagePipe.value(),
        .forwardPipeline = fwdFoliagePipe.value().get(),
        .fieldUniformBuffer = *fieldUbo.value(),
        .heightMaskMap = *hTex,
        .densityMap = *dTex,
        .groundAlbedoMap = *aTex,
        .linearSampler = *sampler.value(),
        .instanceBuffer = *instSsbo.value(),
        .indirectBuffer = *indBuf.value(),
        .tuftVertexBuffer = *tVb.value(),
        .tuftIndexBuffer = *tIb.value(),
        .dispatchGroupsX = 8u,
        .dispatchGroupsY = 8u,
        .pushConstants = {},
    };

    const auto prepared = pipeline.prepareLiveView(view, LiveViewPrepareInput{
        .extent = kExtent,
        .targetFormat = Format::Rgba8Unorm,
        .renderPathRequest = path,
        .camera = {cam.view, proj, cam.world, cam.position},
        .hasDirectionalLight = true,
        .drawItems = items,
        .sceneGeneration = sceneGen++,
        .cameraIdentity = 1,
        .enableDeferredPath = true,
    });
    REQUIRE(prepared.deferredActive == (path == RenderPath::Deferred));

    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    auto cmd = device->createCommandList();
    REQUIRE(cmd.isOk());
    const auto end = pipeline.recordLiveView(
        view, prepared, *cmd.value(), *target.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *cameraBuf.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = items,
            .shadowCasterDrawItems = items,
            .finalColorState = ResourceState::TransferSource,
            .foliageScatter = withFoliage ? &scatterInput : nullptr,
        });
    outDraws = end.stats.mainPassDrawCalls;
    REQUIRE(device->submit(std::move(cmd.value()), *target.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
    pipeline.commitLiveView(view, prepared, true);
    return readbackTarget(*device, *target.value(), kExtent);
  };

  std::uint32_t baseDraws = 0, defDraws = 0, windDraws = 0, cullDraws = 0, fwdDraws = 0;
  const auto fwdImg = renderFrame(RenderPath::Forward, true, 60.0f, 0.0f, 0.0f, fwdDraws);
  const auto baseImg = renderFrame(RenderPath::Deferred, false, 60.0f, 0.0f, 0.0f, baseDraws);
  const auto defImg = renderFrame(RenderPath::Deferred, true, 60.0f, 0.0f, 0.0f, defDraws);
  const auto windImg = renderFrame(RenderPath::Deferred, true, 60.0f, 1.8f, 2.3f, windDraws);
  const auto cullImg = renderFrame(RenderPath::Deferred, true, 2.0f, 0.0f, 0.0f, cullDraws);

  const RgbStats baseRgb = centerRoiMean(baseImg, kExtent);
  const RgbStats defRgb = centerRoiMean(defImg, kExtent);
  const RgbStats cullRgb = centerRoiMean(cullImg, kExtent);
  const RgbStats fwdRgb = centerRoiMean(fwdImg, kExtent);

  CHECK(defDraws == baseDraws + 1u);
  CHECK(defRgb.g > baseRgb.g + 15.0);
  CHECK(defRgb.g > defRgb.r * 1.35);
  CHECK(cullRgb.g < defRgb.g - 15.0);
  CHECK(std::abs(cullRgb.g - baseRgb.g) < 0.5);
  CHECK(fwdRgb.g > baseRgb.g + 20.0);

  double windDiff = 0.0;
  for (std::size_t i = 0; i < defImg.size(); i += 4) {
    windDiff += std::abs(static_cast<int>(defImg[i + 1]) - static_cast<int>(windImg[i + 1]));
  }
  windDiff /= static_cast<double>(kExtent.width * kExtent.height);
  CHECK(windDiff > 0.5);

  view.retire();
  pipeline.shutdown();
}
