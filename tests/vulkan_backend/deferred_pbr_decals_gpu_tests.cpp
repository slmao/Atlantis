// Spec 0352 / ADR 0386: headless real-GPU verification of Deferred PBR G-Buffer Decals under Fatal VVL:
// lit albedo + directional shadow reception, tangent-space normal map shading response, glossy vs matte
// specular roughness contrast, receiver-mask isolation (Geometry vs Foliage), overlapping back-to-front
// compositing, and clean zero-decal baseline restoration.

#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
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

using atlantis::renderer::DecalShape;
using atlantis::renderer::DeferredPbrDecalBatch;
using atlantis::renderer::DeferredPbrDecalsInput;
using atlantis::renderer::DrawItem;
using atlantis::renderer::LiveViewPrepareInput;
using atlantis::renderer::LiveViewRecordBindings;
using atlantis::renderer::Material;
using atlantis::renderer::MaterialAlphaMode;
using atlantis::renderer::MaterialEnvironmentBinding;
using atlantis::renderer::MaterialPushConstantLayout;
using atlantis::renderer::Mesh;
using atlantis::renderer::PbrDecalGpuRecord;
using atlantis::renderer::ProjectedDecalPushConstants;
using atlantis::renderer::RenderPath;
using atlantis::renderer::RenderPipelineShaderSet;
using atlantis::renderer::SceneRenderPipeline;
using atlantis::renderer::SceneRenderView;
using atlantis::renderer::ShaderPairBlob;
using atlantis::renderer::ViewEffectsSettings;
using atlantis::rhi::AddressMode;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::ColorAttachmentLayout;
using atlantis::rhi::ColorBlendMode;
using atlantis::rhi::CullMode;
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

[[nodiscard]] PbrDecalGpuRecord makeAxisAlignedPbrDecal(std::array<float, 3> center, std::array<float, 3> halfExt,
                                                        std::array<float, 4> baseColor, float roughness,
                                                        float metallic, float normalStrength, float albedoWeight,
                                                        float normalWeight, float pbrWeight,
                                                        std::uint32_t receiverMask) {
  const float fx = halfExt[0] * 2.0f;
  const float fy = halfExt[1] * 2.0f;
  const float fz = halfExt[2] * 2.0f;
  PbrDecalGpuRecord rec{};
  rec.decalToWorld = {fx, 0, 0, 0, 0, fy, 0, 0, 0, 0, fz, 0, center[0], center[1], center[2], 1.0f};
  rec.worldToDecal = {1.0f / fx, 0, 0, 0,
                      0, 1.0f / fy, 0, 0,
                      0, 0, 1.0f / fz, 0,
                      -center[0] / fx, -center[1] / fy, -center[2] / fz, 1.0f};
  rec.baseColor = baseColor;
  rec.shapeParams = {static_cast<float>(static_cast<std::uint8_t>(DecalShape::Quad)), 0.0f, 0.0f, 0.0f};
  rec.fadeAndUv = {0.25f, 0.10f, 1.0f, 1.0f};
  rec.pbrFactors = {roughness, metallic, 1.0f, normalStrength};
  rec.albedoWeight = albedoWeight;
  rec.normalWeight = normalWeight;
  rec.pbrWeight = pbrWeight;
  rec.receiverMask = receiverMask;
  return rec;
}

void writeCameraUniform(atlantis::rhi::Buffer& buf, atlantis::rhi::Buffer& shadowBuf, const CameraRig& cam,
                        const std::array<float, 16>& proj, const std::array<float, 16>& lightView,
                        const std::array<float, 16>& lightProj, std::array<float, 3> sunDir,
                        std::array<float, 3> sunColor, float sunIntensity) {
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

[[nodiscard]] std::array<std::uint8_t, 4> samplePixel(const std::vector<std::uint8_t>& rgba, Extent2D ext,
                                                      std::uint32_t x, std::uint32_t y) {
  const std::size_t off = (static_cast<std::size_t>(y) * ext.width + x) * 4U;
  return {rgba[off], rgba[off + 1], rgba[off + 2], rgba[off + 3]};
}

}  // namespace

TEST_CASE("Spec 0352: Deferred PBR G-Buffer decals lit/shadowed albedo, normal map, roughness, receiver mask & overlap",
          "[vulkan_backend][gpu][deferred_pbr_decals][spec0346]") {
  constexpr Extent2D kExtent{128, 128};

  auto manifestRes = loadShaderManifest(ATLANTIS_TEST_SHADER_MANIFEST_PATH);
  REQUIRE(manifestRes.isOk());
  const ShaderManifest& manifest = manifestRes.value();

  auto deviceRes = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Deferred PBR Decals GPU Test", .enableValidationLayers = true});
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

  auto pipeRes = SceneRenderPipeline::create(*device, std::move(shaders), false);
  REQUIRE(pipeRes.isOk());
  SceneRenderPipeline pipeline = std::move(pipeRes.value());
  auto outPipe = pipeline.createOutputTransformPipeline(Format::Rgba8Unorm);
  REQUIRE(outPipe != nullptr);
  pipeline.commitOutputTransformPipeline(Format::Rgba8Unorm, std::move(outPipe));

  SceneRenderView view{};
  pipeline.ensureLiveAttachments(view, kExtent, false, RenderPath::Deferred, true);
  auto offscreenRes = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreenRes.isOk());

  const std::array<std::uint8_t, 4> whitePx{255, 255, 255, 255};
  const std::array<std::uint8_t, 4> flatNormalPx{128, 128, 255, 255};
  const std::array<std::uint8_t, 4> tiltPlusXPx{225, 128, 175, 255};
  const std::array<std::uint8_t, 4> tiltMinusXPx{30, 128, 175, 255};
  auto whiteSrgb = uploadTexture(*device, SampledTextureFormat::Rgba8Srgb, {1, 1}, whitePx);
  auto flatNormal = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, flatNormalPx);
  auto linearWhite = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, whitePx);
  auto tiltPlusX = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, tiltPlusXPx);
  auto tiltMinusX = uploadTexture(*device, SampledTextureFormat::Rgba8Unorm, {1, 1}, tiltMinusXPx);

  auto linearSamplerRes = device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  auto nearestSamplerRes = device->createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(linearSamplerRes.isOk());
  REQUIRE(nearestSamplerRes.isOk());

  // Build DBuffer PBR decal pipelines and unit cube / SSBO / transient targets.
  const auto accumVs = readSpirv(*manifest.resolveVertexSpirv("deferred/pbr_decal_accum"));
  const auto accumFs = readSpirv(*manifest.resolveFragmentSpirv("deferred/pbr_decal_accum"));
  const auto fsVs = readSpirv(*manifest.resolveVertexSpirv("deferred/pbr_decal_apply_surface"));
  const auto applySurfFs = readSpirv(*manifest.resolveFragmentSpirv("deferred/pbr_decal_apply_surface"));
  const auto applyShadFs = readSpirv(*manifest.resolveFragmentSpirv("deferred/pbr_decal_apply_shading"));

  auto accumPipe0 = device->createPipeline({
      .vertexShader = {accumVs.data(), accumVs.size()},
      .fragmentShader = {accumFs.data(), accumFs.size()},
      .vertexInputLayout = atlantis::renderer::projectedDecalVertexInputLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(ProjectedDecalPushConstants),
      .sampledTextureBindingCount = 6u,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .colorBlendMode = ColorBlendMode::PremultipliedAlpha,
      .cullMode = CullMode::Front,
      .colorAttachmentLayout = ColorAttachmentLayout::ThreeHdr,
      .hasVertexStorageBuffer = true,
      .fragmentStorageBufferCount = 1u,
  });
  auto accumPipe1 = device->createPipeline({
      .vertexShader = {accumVs.data(), accumVs.size()},
      .fragmentShader = {accumFs.data(), accumFs.size()},
      .vertexInputLayout = atlantis::renderer::projectedDecalVertexInputLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = sizeof(ProjectedDecalPushConstants),
      .sampledTextureBindingCount = 6u,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .colorBlendMode = ColorBlendMode::PremultipliedAlpha,
      .cullMode = CullMode::Front,
      .colorAttachmentLayout = ColorAttachmentLayout::ThreeHdr,
      .hasVertexStorageBuffer = true,
      .fragmentStorageBufferCount = 1u,
  });
  auto applySurfPipe = device->createPipeline({
      .vertexShader = {fsVs.data(), fsVs.size()},
      .fragmentShader = {applySurfFs.data(), applySurfFs.size()},
      .vertexInputLayout = fullscreenLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = 0u,
      .sampledTextureBindingCount = 1u,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .colorBlendMode = ColorBlendMode::PremultipliedAlphaRgbOnly,
  });
  auto applyShadPipe = device->createPipeline({
      .vertexShader = {fsVs.data(), fsVs.size()},
      .fragmentShader = {applyShadFs.data(), applyShadFs.size()},
      .vertexInputLayout = fullscreenLayout(),
      .colorFormat = HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = 0u,
      .sampledTextureBindingCount = 3u,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .colorBlendMode = ColorBlendMode::Disabled,
  });
  REQUIRE(accumPipe0.isOk());
  REQUIRE(accumPipe1.isOk());
  REQUIRE(applySurfPipe.isOk());
  REQUIRE(applyShadPipe.isOk());

  auto dbuf0 = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
  auto dbuf1 = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
  auto dbuf2 = device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
  REQUIRE(dbuf0.isOk());
  REQUIRE(dbuf1.isOk());
  REQUIRE(dbuf2.isOk());

  const auto cubeVerts = atlantis::renderer::projectedDecalCubeVertices();
  const auto cubeIndices = atlantis::renderer::projectedDecalCubeIndices();
  auto cubeVb = device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(cubeVerts)});
  auto cubeIb =
      device->createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(cubeIndices), .indexType = IndexType::Uint16});
  auto decalSsbo =
      device->createBuffer({.purpose = BufferPurpose::Storage, .sizeBytes = sizeof(PbrDecalGpuRecord) * 16u});
  REQUIRE(cubeVb.isOk());
  REQUIRE(cubeIb.isOk());
  REQUIRE(decalSsbo.isOk());
  std::memcpy(cubeVb.value()->mappedData(), cubeVerts.data(), sizeof(cubeVerts));
  std::memcpy(cubeIb.value()->mappedData(), cubeIndices.data(), sizeof(cubeIndices));

  auto camBuf = device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBytes});
  REQUIRE(camBuf.isOk());

  // Floor (left half Geometry, right half Foliage) + elevated shadow occluder above the left edge.
  Mesh leftFloor = createHorizontalQuad(*device, -4.0f, 0.0f, -4.0f, 4.0f, 0.0f);
  Mesh rightFloor = createHorizontalQuad(*device, 0.0f, 4.0f, -4.0f, 4.0f, 0.0f);
  Mesh occluder = createHorizontalQuad(*device, -4.0f, -1.6f, -3.0f, 3.0f, 2.2f);

  const auto makeFloorMaterial = [&](bool foliageClass) -> Material {
    auto pbrPipe = device->createPipeline({
        .vertexShader = {pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.data(),
                         pipeline.shaders().pbrDirectLitNormalMap.vertexSpirv.size()},
        .fragmentShader = {pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.data(),
                           pipeline.shaders().pbrDirectLitNormalMap.fragmentSpirv.size()},
        .vertexInputLayout = pbrLayout(),
        .colorFormat = HdrFormat::Rgba16Float,
        .depthFormat = DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = 128u,
        .sampledTextureBindingCount = 4u,
    });
    REQUIRE(pbrPipe.isOk());
    return Material(std::move(pbrPipe.value()), MaterialPushConstantLayout::PbrDirectLit, whiteSrgb.get(),
                    linearSamplerRes.value().get(), std::array<float, 4>{0.55f, 0.55f, 0.55f, 1.0f}, 0.0f, 0.85f,
                    MaterialEnvironmentBinding::None, flatNormal.get(), 0.0f, 0.0f, std::array<float, 3>{0, 0, 0},
                    0.0f, 0.0f, 0.0f, std::array<float, 3>{0, 0, 0},
                    foliageClass ? MaterialAlphaMode::Mask : MaterialAlphaMode::Opaque, foliageClass ? 0.5f : 0.0f,
                    whiteSrgb.get(), nullptr, nullptr, foliageClass);
  };
  Material geomMat = makeFloorMaterial(false);
  Material foliageMat = makeFloorMaterial(true);

  const std::array<float, 16> proj = makePerspective(0.9f, 1.0f, 0.1f, 50.0f);
  const std::array<float, 16> lightProj = makeOrtho(6.0f, 6.0f, 0.1f, 30.0f);

  const auto renderFrame = [&](const CameraRig& cam, std::array<float, 3> sunDir, float sunIntensity,
                               std::vector<DrawItem> draws, std::span<const DrawItem> shadowDraws,
                               std::span<const PbrDecalGpuRecord> records,
                               std::span<const DeferredPbrDecalBatch> batches) -> std::vector<std::uint8_t> {
    const float len = std::sqrt(sunDir[0] * sunDir[0] + sunDir[1] * sunDir[1] + sunDir[2] * sunDir[2]);
    const std::array<float, 3> dirNorm{sunDir[0] / len, sunDir[1] / len, sunDir[2] / len};
    const CameraRig lightCam = makeLookAt({-dirNorm[0] * 10.0f, -dirNorm[1] * 10.0f, -dirNorm[2] * 10.0f},
                                          {0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, 1.0f});
    writeCameraUniform(*camBuf.value(), pipeline.shadowLightSpaceBuffer(), cam, proj, lightCam.view, lightProj, dirNorm,
                       {1.0f, 1.0f, 1.0f}, sunIntensity);

    std::optional<DeferredPbrDecalsInput> decalsInput;
    if (!records.empty() && !batches.empty()) {
      std::memcpy(decalSsbo.value()->mappedData(), records.data(), records.size() * sizeof(PbrDecalGpuRecord));
      decalsInput.emplace(DeferredPbrDecalsInput{
          .dbufferTargets = {dbuf0.value().get(), dbuf1.value().get(), dbuf2.value().get()},
          .accumPipeline = *accumPipe0.value(),
          .applySurfacePipeline = *applySurfPipe.value(),
          .applyShadingPipeline = *applyShadPipe.value(),
          .gbufferSampler = *nearestSamplerRes.value(),
          .defaultWhiteTexture = *whiteSrgb,
          .defaultFlatNormalTexture = *flatNormal,
          .defaultLinearWhiteTexture = *linearWhite,
          .defaultSampler = *linearSamplerRes.value(),
          .cubeVertexBuffer = *cubeVb.value(),
          .cubeIndexBuffer = *cubeIb.value(),
          .instanceStorageBuffer = *decalSsbo.value(),
          .pushConstants =
              ProjectedDecalPushConstants{
                  .inverseRelativeProjection = atlantis::renderer::inverseRelativeProjection(cam.view, proj),
                  .inverseExtent = {1.0f / static_cast<float>(kExtent.width), 1.0f / static_cast<float>(kExtent.height)},
                  .firstInstance = 0u,
                  .flags = 0u,
              },
          .batches = batches,
      });
    }

    ViewEffectsSettings effects{};
    effects.blackSkyBackground = true;
    const auto prepared = pipeline.prepareLiveView(
        view,
        LiveViewPrepareInput{
            .extent = kExtent,
            .targetFormat = Format::Rgba8Unorm,
            .renderPathRequest = RenderPath::Deferred,
            .camera = {.view = cam.view, .projection = proj, .worldMatrix = cam.world, .worldPosition = cam.position},
            .effects = effects,
            .hasEnvironment = false,
            .hasDirectionalLight = true,
            .drawItems = draws,
            .sceneGeneration = 1u,
            .cameraIdentity = 1u,
            .enableDeferredPath = true,
            .allowPlanar = false,
            .preserveSampleableDepth = true,
        });
    REQUIRE(prepared.deferredActive);

    auto targetRes = offscreenRes.value()->acquireTarget();
    REQUIRE(targetRes.isOk());
    auto cmdRes = device->createCommandList();
    REQUIRE(cmdRes.isOk());
    static_cast<void>(pipeline.recordLiveView(
        view, prepared, *cmdRes.value(), *targetRes.value(),
        LiveViewRecordBindings{
            .cameraUniformBuffer = *camBuf.value(),
            .outputTransformPipeline = *pipeline.outputTransformPipelineFor(Format::Rgba8Unorm),
            .drawItems = draws,
            .shadowCasterDrawItems = shadowDraws,
            .finalColorState = ResourceState::TransferSource,
            .blackSkyBackground = true,
            .deferredPbrDecals = decalsInput ? &*decalsInput : nullptr,
        }));
    const bool submitted = device->submit(std::move(cmdRes.value()), *targetRes.value()).isOk();
    pipeline.commitLiveView(view, prepared, submitted);
    REQUIRE(submitted);
    REQUIRE(device->waitIdle().isOk());
    return readbackTarget(*device, *targetRes.value(), kExtent);
  };

  const CameraRig topCam = makeLookAt({0.0f, 6.5f, 0.2f}, {0.0f, 0.0f, 0.0f}, {0.0f, 0.0f, -1.0f});
  const std::vector<DrawItem> floorOnly{
      DrawItem{.mesh = &leftFloor, .material = &geomMat, .objectToWorld = makeIdentity()},
      DrawItem{.mesh = &rightFloor, .material = &foliageMat, .objectToWorld = makeIdentity()},
  };
  const std::vector<DrawItem> floorWithOccluder{
      floorOnly[0],
      floorOnly[1],
      DrawItem{.mesh = &occluder, .material = &geomMat, .objectToWorld = makeIdentity()},
  };

  // 0. Baseline with zero PBR decals.
  const auto baselineImg = renderFrame(topCam, {0.0f, -1.0f, 0.0f}, 2.4f, floorOnly, floorOnly, {}, {});
  const auto baseLeft = samplePixel(baselineImg, kExtent, 44, 64);
  const auto baseRight = samplePixel(baselineImg, kExtent, 84, 64);
  REQUIRE(baseLeft[0] > 70);
  REQUIRE(baseRight[0] > 70);

  // 1. Lit albedo + real shadow reception + receiver-mask isolation (Geometry only -> left red, right foliage untouched).
  const std::array<PbrDecalGpuRecord, 1> redRec{{
      makeAxisAlignedPbrDecal({-0.5f, 0.0f, 0.0f}, {3.5f, 0.8f, 3.0f}, {0.95f, 0.08f, 0.08f, 1.0f},
                              0.85f, 0.0f, 0.0f, 1.0f, 0.0f, 1.0f, atlantis::renderer::kDecalReceiverGeometry),
  }};
  const std::array<DeferredPbrDecalBatch, 1> singleBatch{{
      DeferredPbrDecalBatch{.firstInstance = 0u, .instanceCount = 1u, .pipeline = accumPipe0.value().get()},
  }};
  const auto litShadowImg =
      renderFrame(topCam, {0.0f, -1.0f, 0.0f}, 2.4f, floorOnly, floorWithOccluder, redRec, singleBatch);
  const auto shadowedDecalPx = samplePixel(litShadowImg, kExtent, 22, 64);  // under occluder (x ~ -2.3)
  const auto litDecalPx = samplePixel(litShadowImg, kExtent, 54, 64);       // lit Geometry (x ~ -0.5)
  const auto maskedFoliagePx = samplePixel(litShadowImg, kExtent, 84, 64);  // right Foliage (x ~ +1.0)
  CHECK(litDecalPx[0] > litDecalPx[1] + 60);
  CHECK(litDecalPx[0] > shadowedDecalPx[0] * 2);
  CHECK(std::abs(static_cast<int>(maskedFoliagePx[0]) - static_cast<int>(baseRight[0])) <= 2);
  CHECK(std::abs(static_cast<int>(maskedFoliagePx[1]) - static_cast<int>(baseRight[1])) <= 2);

  // 2. Tangent-space normal map directional shading response under grazing sun from +X (dir = (-0.85, -0.52, 0)).
  const std::array<PbrDecalGpuRecord, 2> normalRecs{{
      makeAxisAlignedPbrDecal({-1.5f, 0.0f, 0.0f}, {1.2f, 0.8f, 2.0f}, {0.55f, 0.55f, 0.55f, 1.0f},
                              0.85f, 0.0f, 1.2f, 0.0f, 1.0f, 0.0f, atlantis::renderer::kDecalReceiverDefault),
      makeAxisAlignedPbrDecal({-1.5f, 0.0f, 0.0f}, {1.2f, 0.8f, 2.0f}, {0.55f, 0.55f, 0.55f, 1.0f},
                              0.85f, 0.0f, 1.2f, 0.0f, 1.0f, 0.0f, atlantis::renderer::kDecalReceiverDefault),
  }};
  const std::array<DeferredPbrDecalBatch, 1> plusBatch{{
      DeferredPbrDecalBatch{.firstInstance = 0u, .instanceCount = 1u, .normalTexture = tiltPlusX.get(),
                            .pipeline = accumPipe0.value().get()},
  }};
  const std::array<DeferredPbrDecalBatch, 1> minusBatch{{
      DeferredPbrDecalBatch{.firstInstance = 1u, .instanceCount = 1u, .normalTexture = tiltMinusX.get(),
                            .pipeline = accumPipe1.value().get()},
  }};
  const auto nPlusImg = renderFrame(topCam, {-0.85f, -0.52f, 0.0f}, 2.4f, floorOnly, floorOnly, normalRecs, plusBatch);
  const auto nMinusImg = renderFrame(topCam, {-0.85f, -0.52f, 0.0f}, 2.4f, floorOnly, floorOnly, normalRecs, minusBatch);
  const auto nPlusPx = samplePixel(nPlusImg, kExtent, 40, 64);
  const auto nMinusPx = samplePixel(nMinusImg, kExtent, 40, 64);
  CHECK(nPlusPx[0] > nMinusPx[0] + 35);

  // 3. Glossy vs matte roughness specular contrast (grazing camera & sun aligned in specular reflection!).
  const CameraRig specCam = makeLookAt({-1.5f, 3.0f, 3.0f}, {-1.5f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f});
  const std::array<float, 3> specSun{0.0f, -0.7071f, 0.7071f};
  const std::array<PbrDecalGpuRecord, 1> glossyRec{{
      makeAxisAlignedPbrDecal({-1.5f, 0.0f, 0.0f}, {1.2f, 0.8f, 1.2f}, {0.1f, 0.1f, 0.1f, 1.0f},
                              0.06f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, atlantis::renderer::kDecalReceiverGeometry),
  }};
  const std::array<PbrDecalGpuRecord, 1> matteRec{{
      makeAxisAlignedPbrDecal({-1.5f, 0.0f, 0.0f}, {1.2f, 0.8f, 1.2f}, {0.1f, 0.1f, 0.1f, 1.0f},
                              0.96f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, atlantis::renderer::kDecalReceiverGeometry),
  }};
  const auto glossyImg = renderFrame(specCam, specSun, 3.0f, floorOnly, floorOnly, glossyRec, singleBatch);
  const auto matteImg = renderFrame(specCam, specSun, 3.0f, floorOnly, floorOnly, matteRec, singleBatch);
  const auto glossyPx = samplePixel(glossyImg, kExtent, 64, 64);
  const auto mattePx = samplePixel(matteImg, kExtent, 64, 64);
  CHECK(glossyPx[0] > mattePx[0] + 40);

  // 4. Overlapping back-to-front compositing (opaque blue under 50% red -> purple) & clean clear restores baseline.
  const std::array<PbrDecalGpuRecord, 2> overlapRecs{{
      makeAxisAlignedPbrDecal({-1.5f, 0.0f, 0.0f}, {1.5f, 0.8f, 1.5f}, {0.05f, 0.05f, 0.95f, 1.0f},
                              0.85f, 0.0f, 0.0f, 1.0f, 0.0f, 1.0f, atlantis::renderer::kDecalReceiverGeometry),
      makeAxisAlignedPbrDecal({-1.5f, 0.0f, 0.0f}, {1.5f, 0.8f, 1.5f}, {0.95f, 0.05f, 0.05f, 0.5f},
                              0.85f, 0.0f, 0.0f, 1.0f, 0.0f, 1.0f, atlantis::renderer::kDecalReceiverGeometry),
  }};
  const std::array<DeferredPbrDecalBatch, 1> overlapBatch{{
      DeferredPbrDecalBatch{.firstInstance = 0u, .instanceCount = 2u, .pipeline = accumPipe0.value().get()},
  }};
  const auto overlapImg = renderFrame(topCam, {0.0f, -1.0f, 0.0f}, 2.4f, floorOnly, floorOnly, overlapRecs, overlapBatch);
  const auto overlapPx = samplePixel(overlapImg, kExtent, 40, 64);
  CHECK(overlapPx[0] > 70);
  CHECK(overlapPx[2] > 70);
  CHECK(overlapPx[0] > overlapPx[1] + 25);
  CHECK(overlapPx[2] > overlapPx[1] + 25);

  const auto clearedImg = renderFrame(topCam, {0.0f, -1.0f, 0.0f}, 2.4f, floorOnly, floorOnly, {}, {});
  CHECK(clearedImg == baselineImg);

  view.retire();
  pipeline.shutdown();
}
