// Plan 0023 Milestone 7: real-GPU rendering coverage for
// MaterialKind::PbrDirectLit -- parameter transmission, a mixed
// UnlitTextured+LitTextured+PbrDirectLit scene in one frame, and the
// Spec 0022 regression (a runtime Light/Transform change reflected on
// the next frame). GPU-required (real Device, real Pipeline/Sampler/
// SampledTexture creation, real draw+readback), zero window
// (OffscreenTarget), matching headless_rendering_gpu_tests.cpp's own
// established pattern.

#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/renderer.h>
// Plan 0041 Milestone 2 (Plan 0041 P4): PbrPushConstants is a PRIVATE
// Renderer header, reached by relative path exactly as
// tests/runtime/pbr_reflection_cross_check_tests.cpp already does -- so
// the pipeline push-constant size below is derived, never a second
// hand-kept literal.
#include "../../src/renderer/src/pbr_push_constants.h"
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/shadow_map.h>
#include <atlantis/rhi/types.h>
#include <atlantis/runtime/material_realization.h>
#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/shader_system/reflection_loader.h>
#include <atlantis/shader_system/rhi_integration/vertex_input_mapping.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>

#include "../image_regression/support/tone_mapping_reference.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <fstream>
#include <memory>
#include <optional>
#include <string>
#include <vector>

#include <catch2/catch_test_macros.hpp>

namespace {

using atlantis::renderer::createMaterial;
using atlantis::renderer::createMesh;
using atlantis::renderer::DrawItem;
using atlantis::renderer::Material;
using atlantis::renderer::MaterialPushConstantLayout;
using atlantis::renderer::Mesh;
using atlantis::renderer::Renderer;
using atlantis::rhi::AddressMode;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::CommandList;
using atlantis::rhi::DepthFormat;
using atlantis::rhi::Device;
using atlantis::rhi::Extent2D;
using atlantis::rhi::Filter;
using atlantis::rhi::Format;
using atlantis::rhi::HdrColorTarget;
using atlantis::rhi::HdrFormat;
using atlantis::rhi::OffscreenTarget;
using atlantis::rhi::Pipeline;
using atlantis::rhi::SampledTextureCreateParams;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::SamplerCreateParams;
using atlantis::rhi::VertexInputLayout;
using atlantis::runtime::CameraWorldPositionData;
using atlantis::runtime::computePbrDirectLighting;
using atlantis::runtime::FrameLightingData;
using atlantis::runtime::Vec3;
using atlantis::shader_system::loadReflectionMetadata;
using atlantis::shader_system::ReflectionMetadata;
using atlantis::shader_system::rhi_integration::MeshVertexAttributeSchema;
using atlantis::shader_system::rhi_integration::toVertexInputLayout;
using atlantis::vulkan_backend::createDevice;
using atlantis::vulkan_backend::DeviceCreateParams;

constexpr Extent2D kExtent{64, 64};
constexpr Format kColorFormat = Format::Rgba8Unorm;

[[nodiscard]] std::optional<std::vector<std::uint32_t>> loadSpirvFile(const std::string& path) {
  std::ifstream file(path, std::ios::binary | std::ios::ate);
  if (!file.is_open()) return std::nullopt;
  const std::streamsize sizeBytes = file.tellg();
  if (sizeBytes <= 0 || sizeBytes % 4 != 0) return std::nullopt;
  file.seekg(0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(sizeBytes) / 4);
  if (!file.read(reinterpret_cast<char*>(words.data()), sizeBytes)) return std::nullopt;
  return words;
}

// position/uv/normal only -- no color, unlike the mesh-artifact's own
// real 44-byte stride (Plan 0020/ADR-0063). This file constructs raw
// vertex buffers directly (never round-tripping through the Asset
// System's own cooked mesh format, matching headless_rendering_gpu_tests.cpp's
// own established precedent), so it is free to choose its own minimal,
// sufficient layout -- position@0/uv@1 (UnlitTextured) and
// position@0/uv@1/normal@2 (LitTextured/PbrDirectLit) are both valid
// sub-schemas of this SAME interleaved byte layout, applied via
// independent VertexInputLayout values against the one shared Mesh.
// Plan 0029 Section P13: gains a fourth attribute, tangent -- appended
// trailing, so every existing position/uv/normal-only VertexInputLayout
// below (offsetof-based, never sizeof-based) is completely unaffected.
struct Vertex {
  float position[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};

// Plan 0029 Section P13: a fixed tangent value, (1,0,0,1) -- this
// file's own binding-5 test does not exercise tangent-space math
// correctness (that is Milestone 5's own discriminative-pixel test's
// job); it only needs a well-formed, non-degenerate attribute value to
// feed the new pbr_ibl_normal_map Pipeline's own VertexInput.
constexpr Vertex kTriangleVertices[3] = {
    {{0.0f, -0.5f, 0.0f}, {0.5f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
    {{0.5f, 0.5f, 0.0f}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
    {{-0.5f, 0.5f, 0.0f}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
};
constexpr std::uint16_t kTriangleIndices[3] = {0, 1, 2};

// Plan 0042 Milestone 3 (Plan 0042 Q2, option A, human-ruled 2026-09-24):
// createMesh() now reads a layout's stride and location-0 position offset
// once, to compute the Mesh's bounds centre -- an empty layout is a checked
// programmer error, so these meshes describe their own Vertex bytes.
[[nodiscard]] VertexInputLayout meshPositionLayout() {
  return VertexInputLayout{
      .strideBytes = sizeof(Vertex),
      .attributes = {{.location = 0,
                      .offsetBytes = static_cast<std::uint32_t>(offsetof(Vertex, position)),
                      .format = atlantis::rhi::VertexAttributeFormat::Float3}}};
}
constexpr std::array<float, 16> kIdentityMatrix = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};

[[nodiscard]] std::optional<VertexInputLayout> unlitTexturedLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
      MeshVertexAttributeSchema{.location = 1, .offsetBytes = offsetof(Vertex, uv)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

[[nodiscard]] std::optional<VertexInputLayout> litOrPbrLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
      MeshVertexAttributeSchema{.location = 1, .offsetBytes = offsetof(Vertex, uv)},
      MeshVertexAttributeSchema{.location = 2, .offsetBytes = offsetof(Vertex, normal)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0029 Section P13: pbr_ibl_normal_map.slang's own real VertexInput
// -- location 0/1/2/3 = position/uv/normal/tangent.
[[nodiscard]] std::optional<VertexInputLayout> pbrIblNormalMapLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
      MeshVertexAttributeSchema{.location = 1, .offsetBytes = offsetof(Vertex, uv)},
      MeshVertexAttributeSchema{.location = 2, .offsetBytes = offsetof(Vertex, normal)},
      MeshVertexAttributeSchema{.location = 3, .offsetBytes = offsetof(Vertex, tangent)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0027 Milestone 9 (ADR-0072 D-3): shadow_cast.slang's own real,
// position-only VertexInput -- mirrors runtime_application.cpp's own
// identical shadowCastVertexLayout(), against this file's own Vertex
// struct above (position/uv/normal), not the mesh-artifact's 44-byte one.
[[nodiscard]] std::optional<VertexInputLayout> shadowCastVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0024 Milestone 6/7: the output-transform pass's own fixed vertex
// schema -- NOT sourced from the mesh Vertex struct above, mirrors
// runtime_application.cpp's own identical outputTransformVertexLayout().
[[nodiscard]] std::optional<VertexInputLayout> outputTransformVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = 0},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(float) * 2);
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// The Camera/Lighting/CameraWorldPosition/light-space region (Plan 0023
// Milestone 2, widened by Plan 0027 Milestone 9), built directly --
// mirrors runtime_application.cpp's own real per-frame write sites
// exactly (view/projection at floats 0-31, FrameLightingData at byte
// offset 128, CameraWorldPositionData at byte offset 304), never a
// second, independent layout. CameraMatrices/FrameLightingData/
// CameraWorldPositionData themselves stay byte-for-byte unmodified;
// bytes 320-464 (the _shadowPad tail) are left untouched, matching
// Runtime's own runFrame() which never writes them either.
void writeCameraBuffer(atlantis::rhi::Buffer& buffer, const std::array<float, 16>& view,
                        const std::array<float, 16>& projection, const FrameLightingData& lighting,
                        const CameraWorldPositionData& cameraWorldPosition) {
  auto* data = static_cast<std::byte*>(buffer.mappedData());
  std::memcpy(data, view.data(), sizeof(float) * 16);
  std::memcpy(data + sizeof(float) * 16, projection.data(), sizeof(float) * 16);
  std::memcpy(data + sizeof(float) * 32, &lighting, sizeof(FrameLightingData));
  std::memcpy(data + sizeof(float) * 32 + sizeof(FrameLightingData), &cameraWorldPosition,
              sizeof(CameraWorldPositionData));
  // Plan 0027 Milestone 9 (ADR-0072 D-1/P5): the no-directional-light
  // sentinel (identity view+projection at the fixed 464-byte tail
  // offset) is written unconditionally here too, exactly like
  // Runtime's own runFrame() -- none of this file's own TEST_CASEs
  // configure a real shadow-casting occluder, so the shadow map is
  // always cleared to its own maximum depth (1.0) and computeShadowFactor()
  // must therefore always evaluate to "fully lit," matching every one
  // of this file's existing, unmodified pixel expectations.
  std::memcpy(data + atlantis::runtime::kCameraUniformLightSpaceOffsetBytes, kIdentityMatrix.data(),
              sizeof(float) * 16);
  std::memcpy(data + atlantis::runtime::kCameraUniformLightSpaceOffsetBytes + sizeof(float) * 16, kIdentityMatrix.data(),
              sizeof(float) * 16);
  // Plan 0043 P5 (Spec 0043 R5): no World here, so fog is off -- the
  // tail must still be written, as the buffer is not zero-initialised.
  const atlantis::runtime::FogData fogOff{};
  std::memcpy(data + atlantis::runtime::kCameraUniformFogOffsetBytes, &fogOff, sizeof(atlantis::runtime::FogData));
  // Plan 0061 Stage 2 (Plan P5): the cluster region, from the real builder.
  const atlantis::runtime::ClusterLightData clusterLightData =
      atlantis::runtime::buildClusterLightData(lighting, atlantis::runtime::CameraMatrices{view, projection});
  std::memcpy(data + atlantis::runtime::kCameraUniformClusterOffsetBytes, &clusterLightData, sizeof(clusterLightData));
}

[[nodiscard]] FrameLightingData oneDirectionalLight(float intensity) {
  FrameLightingData lighting;
  lighting.directionalLightCount = 1;
  lighting.directionalLights[0].direction[2] = -1.0f;  // L = -direction = (0,0,1), matching the triangle's normal
  lighting.directionalLights[0].color[0] = 1.0f;
  lighting.directionalLights[0].color[1] = 1.0f;
  lighting.directionalLights[0].color[2] = 1.0f;
  lighting.directionalLights[0].intensity = intensity;
  return lighting;
}

struct PbrTestRig {
  std::unique_ptr<Device> device;
  Mesh mesh;
  std::unique_ptr<atlantis::rhi::SampledTexture> texture;
  std::unique_ptr<atlantis::rhi::Sampler> sampler;
  VertexInputLayout pbrLayout;
  std::vector<std::uint32_t> pbrVertexSpirv;
  std::vector<std::uint32_t> pbrFragmentSpirv;
};

// Shared setup for every TEST_CASE below: a real Device, one shared
// triangle Mesh, one shared solid-Srgb base-color texture+sampler
// (dedicated to this file, never the Asset System's own cooked
// textured_quad_srgb -- this file constructs everything directly,
// matching headless_rendering_gpu_tests.cpp's own established
// precedent), and the real, compiled pbr_direct_lit shader pair.
[[nodiscard]] std::optional<PbrTestRig> setUpPbrTestRig(const std::string& applicationName) {
  auto deviceResult = createDevice(DeviceCreateParams{.applicationName = applicationName, .enableValidationLayers = true});
  if (deviceResult.isErr()) return std::nullopt;
  std::unique_ptr<Device> device = std::move(deviceResult.value());

  auto meshResult = createMesh(*device, meshPositionLayout(), kTriangleVertices, sizeof(kTriangleVertices),
                                kTriangleIndices, 3);
  if (meshResult.isErr()) return std::nullopt;

  constexpr std::uint32_t kTexExtent = 2;
  const std::vector<std::uint8_t> pixelBytes(static_cast<std::size_t>(kTexExtent) * kTexExtent * 4, 0x80);
  auto textureResult = device->createSampledTexture(
      SampledTextureCreateParams{.extent = {kTexExtent, kTexExtent}, .format = SampledTextureFormat::Rgba8Srgb});
  if (textureResult.isErr()) return std::nullopt;
  auto stagingResult = device->createBuffer(
      {.purpose = BufferPurpose::Staging, .sizeBytes = static_cast<std::size_t>(kTexExtent) * kTexExtent * 4});
  if (stagingResult.isErr()) return std::nullopt;
  std::memcpy(stagingResult.value()->mappedData(), pixelBytes.data(), pixelBytes.size());

  auto samplerResult =
      device->createSampler(SamplerCreateParams{.filter = Filter::Linear, .addressMode = AddressMode::Repeat});
  if (samplerResult.isErr()) return std::nullopt;

  // Upload the texture via a real one-pass RenderGraph, matching every
  // other composition root's own identical upload pattern.
  auto commandListResult = device->createCommandList();
  if (commandListResult.isErr()) return std::nullopt;
  {
    atlantis::render_graph::RenderGraphBuilder builder;
    const auto resource = builder.declareResource("pbr-test-texture-upload");
    const auto pass = builder.declarePass("PbrTestTextureUpload");
    builder.writes(pass, resource, atlantis::rhi::ResourceState::TransferDestination);
    builder.setExecute(pass, [&stagingResult, &textureResult](CommandList& cmd) {
      cmd.copyBufferToTexture(*stagingResult.value(), *textureResult.value());
    });
    auto compileResult = builder.compile();
    if (compileResult.isErr()) return std::nullopt;
    const std::vector<atlantis::render_graph::ResourceBinding> bindings{
        {.resource = compileResult.value().resourceAt(0),
         .sampledTexture = textureResult.value().get(),
         .finalState = atlantis::rhi::ResourceState::ShaderRead}};
    atlantis::render_graph::execute(compileResult.value(), bindings, *commandListResult.value());
  }
  auto offscreenForUpload = device->createOffscreenTarget({.extent = kExtent, .format = kColorFormat});
  if (offscreenForUpload.isErr()) return std::nullopt;
  auto uploadTarget = offscreenForUpload.value()->acquireTarget();
  if (uploadTarget.isErr()) return std::nullopt;
  auto submitResult = device->submit(std::move(commandListResult.value()), *uploadTarget.value());
  if (submitResult.isErr()) return std::nullopt;
  if (device->waitIdle().isErr()) return std::nullopt;

  auto pbrVertexSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.vert.spv");
  auto pbrFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.frag.spv");
  if (!pbrVertexSpirv.has_value() || !pbrFragmentSpirv.has_value()) return std::nullopt;
  auto pbrVertexReflectionResult = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) +
                                                           "/pbr_direct_lit.vert.refl.json");
  if (pbrVertexReflectionResult.isErr()) return std::nullopt;
  const auto pbrLayout = litOrPbrLayout(pbrVertexReflectionResult.value());
  if (!pbrLayout.has_value()) return std::nullopt;

  return PbrTestRig{std::move(device),
                     std::move(meshResult.value()),
                     std::move(textureResult.value()),
                     std::move(samplerResult.value()),
                     *pbrLayout,
                     std::move(*pbrVertexSpirv),
                     std::move(*pbrFragmentSpirv)};
}

[[nodiscard]] std::array<std::uint8_t, 4> readCenterPixel(const std::vector<std::uint8_t>& rgba8, std::uint32_t width,
                                                           std::uint32_t height) {
  const std::size_t offset = (static_cast<std::size_t>(height / 2) * width + width / 2) * 4;
  return {rgba8[offset], rgba8[offset + 1], rgba8[offset + 2], rgba8[offset + 3]};
}

// Renders one frame of the shared triangle through `material` into a
// fresh OffscreenTarget, reads it back, and returns the full RGBA8
// buffer. `commandListReuse` is deliberately absent -- each call gets
// its own fresh CommandList/OffscreenTarget/readback Buffer, matching
// this file's own single-shot-per-call convention (no multi-cycle
// fixture needed for these three, independent TEST_CASEs).
[[nodiscard]] std::optional<std::vector<std::uint8_t>> renderOneFrame(Device& device, atlantis::rhi::Buffer& cameraBuffer,
                                                                        const std::vector<DrawItem>& drawItems,
                                                                        Format finalFormat = kColorFormat,
                                                                        float exposureCompensationEv = 0.0f,
                                                                        std::optional<std::array<float, 3>> cameraWorldPosition = std::nullopt) {
  auto depthTextureResult = device.createTexture({.extent = kExtent, .format = DepthFormat::D32Sfloat});
  if (depthTextureResult.isErr()) return std::nullopt;

  auto offscreenResult = device.createOffscreenTarget({.extent = kExtent, .format = finalFormat});
  if (offscreenResult.isErr()) return std::nullopt;
  auto acquireResult = offscreenResult.value()->acquireTarget();
  if (acquireResult.isErr()) return std::nullopt;
  std::unique_ptr<atlantis::rhi::RenderTarget> target = std::move(acquireResult.value());

  auto readbackBufferResult = device.createBuffer(
      {.purpose = BufferPurpose::Readback, .sizeBytes = static_cast<std::size_t>(kExtent.width) * kExtent.height * 4});
  if (readbackBufferResult.isErr()) return std::nullopt;
  std::unique_ptr<atlantis::rhi::Buffer> readbackBuffer = std::move(readbackBufferResult.value());

  // Plan 0024 Milestone 6/7 (ADR-0068 D-1/D-3/D-6): this call's own HDR
  // intermediate, fullscreen-triangle geometry/sampler, and output-
  // transform Pipeline -- everything fresh per call, matching this
  // function's own established "no multi-cycle fixture" convention
  // above.
  auto hdrColorTargetResult = device.createHdrColorTarget({.extent = kExtent});
  if (hdrColorTargetResult.isErr()) return std::nullopt;
  std::unique_ptr<HdrColorTarget> hdrColorTarget = std::move(hdrColorTargetResult.value());

  const float fullscreenTriangleVertices[6] = {-1.0f, -1.0f, 3.0f, -1.0f, -1.0f, 3.0f};
  auto fullscreenTriangleVertexBufferResult =
      device.createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(fullscreenTriangleVertices)});
  if (fullscreenTriangleVertexBufferResult.isErr()) return std::nullopt;
  std::unique_ptr<atlantis::rhi::Buffer> fullscreenTriangleVertexBuffer =
      std::move(fullscreenTriangleVertexBufferResult.value());
  std::memcpy(fullscreenTriangleVertexBuffer->mappedData(), fullscreenTriangleVertices,
              sizeof(fullscreenTriangleVertices));

  const std::uint16_t fullscreenTriangleIndices[3] = {0, 1, 2};
  auto fullscreenTriangleIndexBufferResult =
      device.createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(fullscreenTriangleIndices)});
  if (fullscreenTriangleIndexBufferResult.isErr()) return std::nullopt;
  std::unique_ptr<atlantis::rhi::Buffer> fullscreenTriangleIndexBuffer =
      std::move(fullscreenTriangleIndexBufferResult.value());
  std::memcpy(fullscreenTriangleIndexBuffer->mappedData(), fullscreenTriangleIndices,
              sizeof(fullscreenTriangleIndices));

  auto outputTransformSamplerResult =
      device.createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  if (outputTransformSamplerResult.isErr()) return std::nullopt;
  std::unique_ptr<atlantis::rhi::Sampler> outputTransformSampler = std::move(outputTransformSamplerResult.value());

  const bool useSrgbVariant = finalFormat == Format::Rgba8Srgb || finalFormat == Format::Bgra8Srgb;
  const std::string outputTransformShaderDirectory =
      useSrgbVariant ? ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_SRGB_SHADER_DIR
                     : ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_UNORM_SHADER_DIR;
  const std::string outputTransformShaderName =
      useSrgbVariant ? "output_transform_srgb" : "output_transform_unorm";
  const auto outputTransformVertexSpirv =
      loadSpirvFile(outputTransformShaderDirectory + "/" + outputTransformShaderName + ".vert.spv");
  const auto outputTransformFragmentSpirv =
      loadSpirvFile(outputTransformShaderDirectory + "/" + outputTransformShaderName + ".frag.spv");
  if (!outputTransformVertexSpirv.has_value() || !outputTransformFragmentSpirv.has_value()) return std::nullopt;
  auto outputTransformVertexReflectionResult = loadReflectionMetadata(
      outputTransformShaderDirectory + "/" + outputTransformShaderName + ".vert.refl.json");
  if (outputTransformVertexReflectionResult.isErr()) return std::nullopt;
  const auto outputTransformVertexInputLayout =
      outputTransformVertexLayout(outputTransformVertexReflectionResult.value());
  if (!outputTransformVertexInputLayout.has_value()) return std::nullopt;

  auto outputTransformPipelineResult = device.createPipeline(
      {.vertexShader = {.spirvWords = outputTransformVertexSpirv->data(),
                         .wordCount = outputTransformVertexSpirv->size()},
       .fragmentShader = {.spirvWords = outputTransformFragmentSpirv->data(),
                           .wordCount = outputTransformFragmentSpirv->size()},
       .vertexInputLayout = *outputTransformVertexInputLayout,
       .colorFormat = finalFormat,
       .pushConstantSizeBytes = 32,  // Spec 0220 (was 4, Plan 0031)
       .sampledTextureBindingCount = 1,
       .hasCameraUniformBinding = false,
       .hasDepthAttachment = false});
  if (outputTransformPipelineResult.isErr()) return std::nullopt;
  std::unique_ptr<Pipeline> outputTransformPipeline = std::move(outputTransformPipelineResult.value());

  // Plan 0027 Milestone 9 (ADR-0072 D-1/P9e): a minimal, always-possible
  // real ShadowMap/Sampler/Pipeline/Buffer -- shadowCasterDrawItems
  // stays empty (none of this file's TEST_CASEs configure a real
  // occluder), so the shadow map is always cleared to its own maximum
  // depth (1.0) and never darkens any of this file's existing pixel
  // expectations (see writeCameraBuffer()'s own light-space sentinel
  // write above).
  auto shadowMapResult = device.createShadowMap({.extent = {1024, 1024}});
  if (shadowMapResult.isErr()) return std::nullopt;
  std::unique_ptr<atlantis::rhi::ShadowMap> shadowMap = std::move(shadowMapResult.value());

  auto shadowMapSamplerResult =
      device.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  if (shadowMapSamplerResult.isErr()) return std::nullopt;
  std::unique_ptr<atlantis::rhi::Sampler> shadowMapSampler = std::move(shadowMapSamplerResult.value());

  const auto shadowCastVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.spv");
  const auto shadowCastFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.frag.spv");
  if (!shadowCastVertexSpirv.has_value() || !shadowCastFragmentSpirv.has_value()) return std::nullopt;
  auto shadowCastVertexReflectionResult =
      loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.refl.json");
  if (shadowCastVertexReflectionResult.isErr()) return std::nullopt;
  const auto shadowCastVertexInputLayout = shadowCastVertexLayout(shadowCastVertexReflectionResult.value());
  if (!shadowCastVertexInputLayout.has_value()) return std::nullopt;

  auto shadowCastPipelineResult = device.createPipeline(
      {.vertexShader = {.spirvWords = shadowCastVertexSpirv->data(), .wordCount = shadowCastVertexSpirv->size()},
       .fragmentShader = {.spirvWords = shadowCastFragmentSpirv->data(),
                           .wordCount = shadowCastFragmentSpirv->size()},
       .vertexInputLayout = *shadowCastVertexInputLayout,
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(float) * 16,
       .sampledTextureBindingCount = 0,
       .hasCameraUniformBinding = true,
       .hasDepthAttachment = true,
       .depthWriteEnabled = true,
       .hasColorAttachment = false});
  if (shadowCastPipelineResult.isErr()) return std::nullopt;
  std::unique_ptr<Pipeline> shadowCastPipeline = std::move(shadowCastPipelineResult.value());

  auto shadowLightSpaceBufferResult = device.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = 128});
  if (shadowLightSpaceBufferResult.isErr()) return std::nullopt;
  std::unique_ptr<atlantis::rhi::Buffer> shadowLightSpaceBuffer = std::move(shadowLightSpaceBufferResult.value());

  auto commandListResult = device.createCommandList();
  if (commandListResult.isErr()) return std::nullopt;
  std::unique_ptr<CommandList> commandList = std::move(commandListResult.value());

  Renderer renderer;
  renderer.drawFrame(*commandList, *target, *depthTextureResult.value(), cameraBuffer, drawItems,
                      atlantis::rhi::ResourceState::TransferSource, *hdrColorTarget, *fullscreenTriangleVertexBuffer,
                      *fullscreenTriangleIndexBuffer, *outputTransformPipeline, *outputTransformSampler,
                      exposureCompensationEv, nullptr, nullptr, *shadowMap, *shadowMapSampler, *shadowCastPipeline,
                      *shadowLightSpaceBuffer, {}, cameraWorldPosition);

  atlantis::render_graph::RenderGraphBuilder copyBuilder;
  const auto copyResource = copyBuilder.declareResource("color-copy");
  const auto copyPass = copyBuilder.declarePass("copy-to-buffer");
  copyBuilder.writes(copyPass, copyResource, atlantis::rhi::ResourceState::TransferSource);
  copyBuilder.setExecute(copyPass, [&target, &readbackBuffer](CommandList& cmd) {
    cmd.copyRenderTargetToBuffer(*target, *readbackBuffer);
  });
  auto copyCompileResult = copyBuilder.compile();
  if (copyCompileResult.isErr()) return std::nullopt;
  const std::vector<atlantis::render_graph::ResourceBinding> copyBindings{
      {.resource = copyCompileResult.value().resourceAt(0),
       .target = target.get(),
       .incomingState = atlantis::rhi::ResourceState::TransferSource}};
  atlantis::render_graph::execute(copyCompileResult.value(), copyBindings, *commandList);

  auto submitResult = device.submit(std::move(commandList), *target);
  if (submitResult.isErr()) return std::nullopt;
  if (device.waitIdle().isErr()) return std::nullopt;

  const auto* readbackData = static_cast<const std::uint8_t*>(readbackBuffer->mappedData());
  if (readbackData == nullptr) return std::nullopt;
  return std::vector<std::uint8_t>(readbackData, readbackData + static_cast<std::size_t>(kExtent.width) * kExtent.height * 4);
}

}  // namespace

TEST_CASE("PbrDirectLit parameter transmission: two draws differing only in metallicFactor produce different "
          "captured pixels",
          "[runtime][gpu][pbr][render]") {
  auto rigOpt = setUpPbrTestRig("Atlantis PBR Render GPU Tests (parameter transmission)");
  REQUIRE(rigOpt.has_value());
  PbrTestRig& rig = *rigOpt;

  auto cameraBufferResult =
      // Plan 0027 Milestone 9 (ADR-0072 D-9/P9d): widened from 320 to the new 592-byte PBR camera-buffer
      // tail (light-space view+projection, P5) -- CameraMatrices/FrameLightingData/CameraWorldPositionData
      // themselves stay byte-for-byte unmodified (writeCameraBuffer()'s own offsets below are untouched).
      rig.device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBufferResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> cameraBuffer = std::move(cameraBufferResult.value());
  const FrameLightingData lighting = oneDirectionalLight(2.0f);
  writeCameraBuffer(*cameraBuffer, kIdentityMatrix, kIdentityMatrix, lighting, CameraWorldPositionData{0, 0, 5, 0});

  auto makeMaterial = [&](float metallicFactor, float roughnessFactor) -> std::optional<Material> {
    auto materialResult = createMaterial(
        *rig.device,
        {.vertexShader = {.spirvWords = rig.pbrVertexSpirv.data(), .wordCount = rig.pbrVertexSpirv.size()},
         .fragmentShader = {.spirvWords = rig.pbrFragmentSpirv.data(), .wordCount = rig.pbrFragmentSpirv.size()},
         .vertexInputLayout = rig.pbrLayout,
         .colorFormat = HdrFormat::Rgba16Float,  // Plan 0024 Milestone 6/7: geometry Pipeline, not the final target.
         .depthFormat = DepthFormat::D32Sfloat,
         .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
         .sampledTextureBindingCount = 3},
        rig.texture.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
        std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, metallicFactor, roughnessFactor, atlantis::renderer::MaterialEnvironmentBinding::None,
        /*normalMapTexture=*/nullptr, 0.0f, 0.0f, std::array<float, 3>{0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0.0f, 0.0f, 0.0f}, atlantis::renderer::MaterialAlphaMode::Opaque, 0.0f,
        /*emissiveTexture=*/rig.texture.get());
    if (materialResult.isErr()) return std::nullopt;
    return std::move(materialResult.value());
  };

  auto dielectricMaterial = makeMaterial(0.0f, 0.5f);
  auto metallicMaterial = makeMaterial(1.0f, 0.5f);
  REQUIRE(dielectricMaterial.has_value());
  REQUIRE(metallicMaterial.has_value());

  DrawItem item;
  item.mesh = &rig.mesh;
  item.objectToWorld = kIdentityMatrix;

  item.material = &*dielectricMaterial;
  auto dielectricPixels = renderOneFrame(*rig.device, *cameraBuffer, {item});
  REQUIRE(dielectricPixels.has_value());

  item.material = &*metallicMaterial;
  auto metallicPixels = renderOneFrame(*rig.device, *cameraBuffer, {item});
  REQUIRE(metallicPixels.has_value());

  const auto dielectricCenter = readCenterPixel(*dielectricPixels, kExtent.width, kExtent.height);
  const auto metallicCenter = readCenterPixel(*metallicPixels, kExtent.width, kExtent.height);
  CHECK(dielectricCenter != metallicCenter);

  // The same real cross-check, varying ONLY roughnessFactor this time
  // (metallic held fixed) -- confirms roughnessFactor's own real
  // transmission through the push-constant payload independently of
  // metallicFactor's own.
  auto roughMaterial = makeMaterial(0.0f, 0.9f);
  auto smoothMaterial = makeMaterial(0.0f, 0.1f);
  REQUIRE(roughMaterial.has_value());
  REQUIRE(smoothMaterial.has_value());

  item.material = &*roughMaterial;
  auto roughPixels = renderOneFrame(*rig.device, *cameraBuffer, {item});
  REQUIRE(roughPixels.has_value());

  item.material = &*smoothMaterial;
  auto smoothPixels = renderOneFrame(*rig.device, *cameraBuffer, {item});
  REQUIRE(smoothPixels.has_value());

  const auto roughCenter = readCenterPixel(*roughPixels, kExtent.width, kExtent.height);
  const auto smoothCenter = readCenterPixel(*smoothPixels, kExtent.width, kExtent.height);
  CHECK(roughCenter != smoothCenter);
}

TEST_CASE("A mixed UnlitTextured+LitTextured+PbrDirectLit scene renders all three DrawItems in one frame without "
          "error under both final-target format classes, with display-equivalent output",
          "[runtime][gpu][pbr][render]") {
  auto rigOpt = setUpPbrTestRig("Atlantis PBR Render GPU Tests (mixed scene)");
  REQUIRE(rigOpt.has_value());
  PbrTestRig& rig = *rigOpt;

  auto unlitVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.vert.spv");
  auto unlitFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.frag.spv");
  REQUIRE(unlitVertexSpirv.has_value());
  REQUIRE(unlitFragmentSpirv.has_value());
  auto unlitVertexReflectionResult = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) +
                                                             "/textured_quad.vert.refl.json");
  REQUIRE(unlitVertexReflectionResult.isOk());
  const auto unlitLayout = unlitTexturedLayout(unlitVertexReflectionResult.value());
  REQUIRE(unlitLayout.has_value());

  auto litVertexSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.vert.spv");
  auto litFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.frag.spv");
  REQUIRE(litVertexSpirv.has_value());
  REQUIRE(litFragmentSpirv.has_value());
  auto litVertexReflectionResult = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR) +
                                                           "/lit_textured.vert.refl.json");
  REQUIRE(litVertexReflectionResult.isOk());
  const auto litLayout = litOrPbrLayout(litVertexReflectionResult.value());
  REQUIRE(litLayout.has_value());

  auto unlitMaterialResult = createMaterial(
      *rig.device,
      {.vertexShader = {.spirvWords = unlitVertexSpirv->data(), .wordCount = unlitVertexSpirv->size()},
       .fragmentShader = {.spirvWords = unlitFragmentSpirv->data(), .wordCount = unlitFragmentSpirv->size()},
       .vertexInputLayout = *unlitLayout,
       .colorFormat = HdrFormat::Rgba16Float,  // Plan 0024 Milestone 6/7: geometry Pipeline, not the final target.
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(float) * 16,
       .sampledTextureBindingCount = 1},
      rig.texture.get(), rig.sampler.get());
  REQUIRE(unlitMaterialResult.isOk());

  auto litMaterialResult = createMaterial(
      *rig.device,
      {.vertexShader = {.spirvWords = litVertexSpirv->data(), .wordCount = litVertexSpirv->size()},
       .fragmentShader = {.spirvWords = litFragmentSpirv->data(), .wordCount = litFragmentSpirv->size()},
       .vertexInputLayout = *litLayout,
       .colorFormat = HdrFormat::Rgba16Float,  // Plan 0024 Milestone 6/7: geometry Pipeline, not the final target.
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(float) * 16,
       .sampledTextureBindingCount = 1},
      rig.texture.get(), rig.sampler.get());
  REQUIRE(litMaterialResult.isOk());

  auto pbrMaterialResult = createMaterial(
      *rig.device,
      {.vertexShader = {.spirvWords = rig.pbrVertexSpirv.data(), .wordCount = rig.pbrVertexSpirv.size()},
       .fragmentShader = {.spirvWords = rig.pbrFragmentSpirv.data(), .wordCount = rig.pbrFragmentSpirv.size()},
       .vertexInputLayout = rig.pbrLayout,
       .colorFormat = HdrFormat::Rgba16Float,  // Plan 0024 Milestone 6/7: geometry Pipeline, not the final target.
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
       .sampledTextureBindingCount = 3},
      rig.texture.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
      std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 1.0f, 0.3f, atlantis::renderer::MaterialEnvironmentBinding::None,
      /*normalMapTexture=*/nullptr, 0.0f, 0.0f, std::array<float, 3>{0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
      std::array<float, 3>{0.0f, 0.0f, 0.0f}, atlantis::renderer::MaterialAlphaMode::Opaque, 0.0f,
      /*emissiveTexture=*/rig.texture.get());
  REQUIRE(pbrMaterialResult.isOk());

  auto cameraBufferResult =
      // Plan 0027 Milestone 9 (ADR-0072 D-9/P9d): widened from 320 to the new 592-byte PBR camera-buffer
      // tail (light-space view+projection, P5) -- CameraMatrices/FrameLightingData/CameraWorldPositionData
      // themselves stay byte-for-byte unmodified (writeCameraBuffer()'s own offsets below are untouched).
      rig.device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBufferResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> cameraBuffer = std::move(cameraBufferResult.value());
  const FrameLightingData lighting = oneDirectionalLight(2.0f);
  writeCameraBuffer(*cameraBuffer, kIdentityMatrix, kIdentityMatrix, lighting, CameraWorldPositionData{0, 0, 5, 0});

  // Three DrawItems, translated apart along X so each lands in its own
  // distinct screen-space third -- objectToWorld's own translation
  // column (Plan 0014's own established shape), never a new field.
  auto translated = [](float dx) {
    std::array<float, 16> m = kIdentityMatrix;
    m[12] = dx;
    return m;
  };

  DrawItem unlitItem;
  unlitItem.mesh = &rig.mesh;
  unlitItem.material = &unlitMaterialResult.value();
  unlitItem.objectToWorld = translated(-0.6f);

  DrawItem litItem;
  litItem.mesh = &rig.mesh;
  litItem.material = &litMaterialResult.value();
  litItem.objectToWorld = translated(0.0f);

  DrawItem pbrItem;
  pbrItem.mesh = &rig.mesh;
  pbrItem.material = &pbrMaterialResult.value();
  pbrItem.objectToWorld = translated(0.6f);

  const std::vector<DrawItem> drawItems{unlitItem, litItem, pbrItem};
  auto unormPixels = renderOneFrame(*rig.device, *cameraBuffer, drawItems, Format::Rgba8Unorm);
  auto srgbPixels = renderOneFrame(*rig.device, *cameraBuffer, drawItems, Format::Rgba8Srgb);
  REQUIRE(unormPixels.has_value());
  REQUIRE(srgbPixels.has_value());
  REQUIRE(unormPixels->size() == srgbPixels->size());

  // ADR-0068 D-6: the UNORM shader's manual OETF and the sRGB target's
  // fixed-function encode are two implementations of the same display
  // transfer. Rounding may differ by one 8-bit code value; exact byte
  // equality is deliberately not required.
  constexpr int kDisplayEquivalenceChannelTolerance = 1;
  int maximumChannelDifference = 0;
  for (std::size_t i = 0; i < unormPixels->size(); ++i) {
    const int difference = std::abs(static_cast<int>((*unormPixels)[i]) - static_cast<int>((*srgbPixels)[i]));
    maximumChannelDifference = std::max(maximumChannelDifference, difference);
  }
  CHECK(maximumChannelDifference <= kDisplayEquivalenceChannelTolerance);

  // Sample one column inside each translated triangle's own expected
  // screen region (left third / center / right third) at the vertical
  // midline, where kTriangleVertices' own shape guarantees coverage.
  const auto sampleAt = [&](const std::vector<std::uint8_t>& pixels, std::uint32_t x, std::uint32_t y) {
    const std::size_t requestedOffset = (static_cast<std::size_t>(y) * kExtent.width + x) * 4;
    return std::array<std::uint8_t, 4>{pixels[requestedOffset], pixels[requestedOffset + 1],
                                       pixels[requestedOffset + 2], pixels[requestedOffset + 3]};
  };
  const auto hasThreeDrawnRegions = [&](const std::vector<std::uint8_t>& pixels) {
    const auto background = sampleAt(pixels, 0, 0);
    const auto leftPixel = sampleAt(pixels, kExtent.width / 6, kExtent.height / 2);
    const auto centerPixel = sampleAt(pixels, kExtent.width / 2, kExtent.height / 2);
    const auto rightPixel = sampleAt(pixels, kExtent.width - kExtent.width / 6, kExtent.height / 2);
    const auto differsFromBackground = [&](const std::array<std::uint8_t, 4>& pixel) {
      return std::abs(static_cast<int>(pixel[0]) - static_cast<int>(background[0])) > 5 ||
             std::abs(static_cast<int>(pixel[1]) - static_cast<int>(background[1])) > 5 ||
             std::abs(static_cast<int>(pixel[2]) - static_cast<int>(background[2])) > 5;
    };
    return differsFromBackground(leftPixel) && differsFromBackground(centerPixel) &&
           differsFromBackground(rightPixel);
  };
  CHECK(hasThreeDrawnRegions(*unormPixels));
  CHECK(hasThreeDrawnRegions(*srgbPixels));
}

TEST_CASE("A Blend receiver matches the all-light list across a point light's range boundary",
          "[runtime][gpu][pbr][render][point-light-rejection]") {
  using atlantis::renderer::MaterialAlphaMode;
  using atlantis::runtime::kCameraUniformBufferSizeBytes;
  using atlantis::runtime::kCameraUniformClusterOffsetBytes;
  auto rigResult = setUpPbrTestRig("Atlantis clustered Blend receiver");
  REQUIRE(rigResult.has_value());
  auto& rig = *rigResult;
  auto material = createMaterial(
      *rig.device,
      {.vertexShader = {.spirvWords = rig.pbrVertexSpirv.data(), .wordCount = rig.pbrVertexSpirv.size()},
       .fragmentShader = {.spirvWords = rig.pbrFragmentSpirv.data(), .wordCount = rig.pbrFragmentSpirv.size()},
       .vertexInputLayout = rig.pbrLayout,
       .colorFormat = HdrFormat::Rgba16Float,
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
       .sampledTextureBindingCount = 3,
       .depthWriteEnabled = false,
       .colorBlendMode = atlantis::rhi::ColorBlendMode::AlphaBlend},
      rig.texture.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
      {1.0f, 1.0f, 1.0f, 0.5f}, 0.0f, 0.5f, atlantis::renderer::MaterialEnvironmentBinding::None,
      nullptr, 0.0f, 0.0f, {}, 0.0f, 0.0f, 0.0f, {}, MaterialAlphaMode::Blend, 0.0f, rig.texture.get());
  REQUIRE(material.isOk());
  auto cameraBuffer = rig.device->createBuffer({.purpose = BufferPurpose::Uniform,
                                                .sizeBytes = kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBuffer.isOk());

  DrawItem receiver;
  receiver.mesh = &rig.mesh;
  receiver.material = &material.value();
  receiver.objectToWorld = kIdentityMatrix;
  receiver.objectToWorld[14] = -3.0f;
  const auto projection = atlantis::runtime::perspectiveMatrix(1.0f, 1.0f, 0.1f, 100.0f);
  FrameLightingData lights{};
  lights.pointLightCount = 2;
  lights.pointLights[0] = {{0.0f, 0.0f, -2.5f}, 3.0f, {1.0f, 1.0f, 1.0f}, -0.0f};
  lights.pointLights[1] = lights.pointLights[0];
  lights.pointLights[1].intensity = 8.0f;

  const auto render = [&](float radius, bool reference) {
    lights.pointLights[1].range = radius;
    auto& buffer = *cameraBuffer.value();
    writeCameraBuffer(buffer, kIdentityMatrix, projection, lights, CameraWorldPositionData{});
    if (reference) {
      const auto clusters = atlantis::runtime::allLightsClusterLightData(lights, {kIdentityMatrix, projection});
      auto* mapped = static_cast<std::byte*>(buffer.mappedData());
      std::memcpy(mapped + kCameraUniformClusterOffsetBytes, &clusters, sizeof(clusters));
    }
    return renderOneFrame(*rig.device, buffer, {receiver}, kColorFormat, 0.0f, std::array<float, 3>{});
  };
  const auto outside = render(0.49f, false);
  const auto inside = render(0.80f, false);
  REQUIRE(outside.has_value());
  REQUIRE(inside.has_value());
  CHECK(outside == render(0.49f, true));
  CHECK(inside == render(0.80f, true));
  CHECK(readCenterPixel(*inside, kExtent.width, kExtent.height)[0] >
        readCenterPixel(*outside, kExtent.width, kExtent.height)[0]);
}
TEST_CASE("Above-1.0 PBR radiance survives the HDR intermediate and follows Reinhard roll-off instead of clipping",
          "[runtime][gpu][pbr][render][hdr][tone_mapping]") {
  auto rigOpt = setUpPbrTestRig("Atlantis PBR Render GPU Tests (HDR roll-off)");
  REQUIRE(rigOpt.has_value());
  PbrTestRig& rig = *rigOpt;

  auto materialResult = createMaterial(
      *rig.device,
      {.vertexShader = {.spirvWords = rig.pbrVertexSpirv.data(), .wordCount = rig.pbrVertexSpirv.size()},
       .fragmentShader = {.spirvWords = rig.pbrFragmentSpirv.data(), .wordCount = rig.pbrFragmentSpirv.size()},
       .vertexInputLayout = rig.pbrLayout,
       .colorFormat = HdrFormat::Rgba16Float,
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
       .sampledTextureBindingCount = 3},
      rig.texture.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
      std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.5f, atlantis::renderer::MaterialEnvironmentBinding::None,
      /*normalMapTexture=*/nullptr, 0.0f, 0.0f, std::array<float, 3>{0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
      std::array<float, 3>{0.0f, 0.0f, 0.0f}, atlantis::renderer::MaterialAlphaMode::Opaque, 0.0f,
      /*emissiveTexture=*/rig.texture.get());
  REQUIRE(materialResult.isOk());

  auto cameraBufferResult =
      // Plan 0027 Milestone 9 (ADR-0072 D-9/P9d): widened from 320 to the new 592-byte PBR camera-buffer
      // tail (light-space view+projection, P5) -- CameraMatrices/FrameLightingData/CameraWorldPositionData
      // themselves stay byte-for-byte unmodified (writeCameraBuffer()'s own offsets below are untouched).
      rig.device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBufferResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> cameraBuffer = std::move(cameraBufferResult.value());

  DrawItem item;
  item.mesh = &rig.mesh;
  item.material = &materialResult.value();
  item.objectToWorld = kIdentityMatrix;

  constexpr float kLowerHdrIntensity = 32.0f;
  constexpr float kHigherHdrIntensity = 128.0f;
  const float encodedTextureValue = 128.0f / 255.0f;
  const float linearTextureValue =
      std::pow((encodedTextureValue + 0.055f) / 1.055f, 2.4f);  // exact sRGB EOTF branch for 0x80
  const Vec3 baseColor{linearTextureValue, linearTextureValue, linearTextureValue};
  const Vec3 lowerHdr = computePbrDirectLighting(Vec3{0, 0, 0}, Vec3{0, 0, 1}, Vec3{0, 0, 5}, baseColor,
                                                  0.0f, 0.5f, oneDirectionalLight(kLowerHdrIntensity));
  const Vec3 higherHdr = computePbrDirectLighting(Vec3{0, 0, 0}, Vec3{0, 0, 1}, Vec3{0, 0, 5}, baseColor,
                                                   0.0f, 0.5f, oneDirectionalLight(kHigherHdrIntensity));
  REQUIRE(lowerHdr.x > 1.0f);
  REQUIRE(higherHdr.x > lowerHdr.x);
  REQUIRE(atlantis::image_regression::tonemapAndEncodeUnorm(higherHdr.x) >
          atlantis::image_regression::tonemapAndEncodeUnorm(lowerHdr.x));
  REQUIRE(atlantis::image_regression::tonemapAndEncodeUnorm(higherHdr.x) < 1.0f);

  writeCameraBuffer(*cameraBuffer, kIdentityMatrix, kIdentityMatrix, oneDirectionalLight(kLowerHdrIntensity),
                     CameraWorldPositionData{0, 0, 5, 0});
  auto lowerPixels = renderOneFrame(*rig.device, *cameraBuffer, {item}, Format::Rgba8Unorm);
  REQUIRE(lowerPixels.has_value());

  writeCameraBuffer(*cameraBuffer, kIdentityMatrix, kIdentityMatrix, oneDirectionalLight(kHigherHdrIntensity),
                     CameraWorldPositionData{0, 0, 5, 0});
  auto higherPixels = renderOneFrame(*rig.device, *cameraBuffer, {item}, Format::Rgba8Unorm);
  REQUIRE(higherPixels.has_value());

  const auto lowerCenter = readCenterPixel(*lowerPixels, kExtent.width, kExtent.height);
  const auto higherCenter = readCenterPixel(*higherPixels, kExtent.width, kExtent.height);
  CHECK(higherCenter[0] > lowerCenter[0]);
  CHECK(higherCenter[1] > lowerCenter[1]);
  CHECK(higherCenter[2] > lowerCenter[2]);
  CHECK(higherCenter[0] < 255);
  CHECK(higherCenter[1] < 255);
  CHECK(higherCenter[2] < 255);
}

// Plan 0031 Milestone 3: real-GPU proof that exposureCompensationEv
// actually reaches the output-transform pass and brightens/darkens the
// final captured pixel, at a fixed scene/light/camera -- the same rig
// this file's own "Above-1.0 PBR radiance..." test above already
// establishes, reusing kLowerHdrIntensity's own already-real-GPU-
// verified ">1.0" case, varying only exposureCompensationEv (not light
// intensity). Ordering, not exact analytical values, is what is
// asserted here -- mirroring the roll-off test's own established
// methodology exactly.
TEST_CASE("Real-GPU: exposureCompensationEv = -1/0/+1 produces a strictly brightening, unsaturated captured pixel",
          "[runtime][gpu][pbr][render][hdr][tone_mapping][exposure]") {
  auto rigOpt = setUpPbrTestRig("Atlantis PBR Render GPU Tests (exposure monotonicity)");
  REQUIRE(rigOpt.has_value());
  PbrTestRig& rig = *rigOpt;

  auto materialResult = createMaterial(
      *rig.device,
      {.vertexShader = {.spirvWords = rig.pbrVertexSpirv.data(), .wordCount = rig.pbrVertexSpirv.size()},
       .fragmentShader = {.spirvWords = rig.pbrFragmentSpirv.data(), .wordCount = rig.pbrFragmentSpirv.size()},
       .vertexInputLayout = rig.pbrLayout,
       .colorFormat = HdrFormat::Rgba16Float,
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
       .sampledTextureBindingCount = 3},
      rig.texture.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
      std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.5f, atlantis::renderer::MaterialEnvironmentBinding::None,
      /*normalMapTexture=*/nullptr, 0.0f, 0.0f, std::array<float, 3>{0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
      std::array<float, 3>{0.0f, 0.0f, 0.0f}, atlantis::renderer::MaterialAlphaMode::Opaque, 0.0f,
      /*emissiveTexture=*/rig.texture.get());
  REQUIRE(materialResult.isOk());

  auto cameraBufferResult = rig.device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBufferResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> cameraBuffer = std::move(cameraBufferResult.value());

  DrawItem item;
  item.mesh = &rig.mesh;
  item.material = &materialResult.value();
  item.objectToWorld = kIdentityMatrix;

  // The same real light intensity the roll-off test above already
  // proves (analytically and, via the shared BRDF's own real linearity
  // in intensity, cited in Plan 0031 Milestone 3) keeps this scene's
  // own linear radiance in the > 1.0, real-HDR-roll-off regime, with
  // enough headroom in both directions for a half/double multiplier.
  constexpr float kFixedIntensity = 32.0f;
  writeCameraBuffer(*cameraBuffer, kIdentityMatrix, kIdentityMatrix, oneDirectionalLight(kFixedIntensity),
                     CameraWorldPositionData{0, 0, 5, 0});

  auto darkerPixels = renderOneFrame(*rig.device, *cameraBuffer, {item}, Format::Rgba8Unorm, -1.0f);
  REQUIRE(darkerPixels.has_value());
  auto baselinePixels = renderOneFrame(*rig.device, *cameraBuffer, {item}, Format::Rgba8Unorm, 0.0f);
  REQUIRE(baselinePixels.has_value());
  auto brighterPixels = renderOneFrame(*rig.device, *cameraBuffer, {item}, Format::Rgba8Unorm, 1.0f);
  REQUIRE(brighterPixels.has_value());

  const auto darkerCenter = readCenterPixel(*darkerPixels, kExtent.width, kExtent.height);
  const auto baselineCenter = readCenterPixel(*baselinePixels, kExtent.width, kExtent.height);
  const auto brighterCenter = readCenterPixel(*brighterPixels, kExtent.width, kExtent.height);

  CHECK(darkerCenter[0] < baselineCenter[0]);
  CHECK(darkerCenter[1] < baselineCenter[1]);
  CHECK(darkerCenter[2] < baselineCenter[2]);
  CHECK(baselineCenter[0] < brighterCenter[0]);
  CHECK(baselineCenter[1] < brighterCenter[1]);
  CHECK(baselineCenter[2] < brighterCenter[2]);

  // Non-saturation headroom -- proven analytically in Plan 0031
  // Milestone 3 (linearity in intensity + this file's own already-real-
  // GPU-verified kHigherHdrIntensity = 128.0 case above staying < 255),
  // not merely hoped for.
  CHECK(brighterCenter[0] < 255);
  CHECK(brighterCenter[1] < 255);
  CHECK(brighterCenter[2] < 255);
  CHECK(darkerCenter[0] > 0);
  CHECK(darkerCenter[1] > 0);
  CHECK(darkerCenter[2] > 0);
}

TEST_CASE("PbrDirectLit reflects a runtime Light intensity change on the next frame, exactly like LitTextured "
          "(Spec 0022 regression)",
          "[runtime][gpu][pbr][render][light]") {
  auto rigOpt = setUpPbrTestRig("Atlantis PBR Render GPU Tests (Spec 0022 regression)");
  REQUIRE(rigOpt.has_value());
  PbrTestRig& rig = *rigOpt;

  auto materialResult = createMaterial(
      *rig.device,
      {.vertexShader = {.spirvWords = rig.pbrVertexSpirv.data(), .wordCount = rig.pbrVertexSpirv.size()},
       .fragmentShader = {.spirvWords = rig.pbrFragmentSpirv.data(), .wordCount = rig.pbrFragmentSpirv.size()},
       .vertexInputLayout = rig.pbrLayout,
       .colorFormat = HdrFormat::Rgba16Float,  // Plan 0024 Milestone 6/7: geometry Pipeline, not the final target.
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
       .sampledTextureBindingCount = 3},
      rig.texture.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
      std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.5f, atlantis::renderer::MaterialEnvironmentBinding::None,
      /*normalMapTexture=*/nullptr, 0.0f, 0.0f, std::array<float, 3>{0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
      std::array<float, 3>{0.0f, 0.0f, 0.0f}, atlantis::renderer::MaterialAlphaMode::Opaque, 0.0f,
      /*emissiveTexture=*/rig.texture.get());
  REQUIRE(materialResult.isOk());

  auto cameraBufferResult =
      // Plan 0027 Milestone 9 (ADR-0072 D-9/P9d): widened from 320 to the new 592-byte PBR camera-buffer
      // tail (light-space view+projection, P5) -- CameraMatrices/FrameLightingData/CameraWorldPositionData
      // themselves stay byte-for-byte unmodified (writeCameraBuffer()'s own offsets below are untouched).
      rig.device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBufferResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> cameraBuffer = std::move(cameraBufferResult.value());

  DrawItem item;
  item.mesh = &rig.mesh;
  item.material = &materialResult.value();
  item.objectToWorld = kIdentityMatrix;

  // "Frame" 1: dim light.
  writeCameraBuffer(*cameraBuffer, kIdentityMatrix, kIdentityMatrix, oneDirectionalLight(0.5f),
                     CameraWorldPositionData{0, 0, 5, 0});
  auto dimPixels = renderOneFrame(*rig.device, *cameraBuffer, {item});
  REQUIRE(dimPixels.has_value());
  const auto dimCenter = readCenterPixel(*dimPixels, kExtent.width, kExtent.height);

  // "Frame" 2: SAME Material/Pipeline, no re-realization -- only the
  // camera buffer's own mapped bytes change, exactly matching
  // runFrame()'s own real, unconditional per-frame FrameLightingData
  // republish (Plan 0022's own corrected, dynamic contract).
  writeCameraBuffer(*cameraBuffer, kIdentityMatrix, kIdentityMatrix, oneDirectionalLight(4.0f),
                     CameraWorldPositionData{0, 0, 5, 0});
  auto brightPixels = renderOneFrame(*rig.device, *cameraBuffer, {item});
  REQUIRE(brightPixels.has_value());
  const auto brightCenter = readCenterPixel(*brightPixels, kExtent.width, kExtent.height);

  // Strictly brighter -- matching lighting_demo_gpu_tests.cpp's own
  // identical "increasing intensity strictly brightens" precedent.
  CHECK(brightCenter[0] > dimCenter[0]);
  CHECK(brightCenter[1] > dimCenter[1]);
  CHECK(brightCenter[2] > dimCenter[2]);
}

// Plan 0029 Section P13 (ADR-0074 Section 3): the one new, real
// verification requirement that specifically exercises binding 5 --
// creates a real Pipeline with sampledTextureBindingCount == 5 from
// the real pbr_ibl_normal_map shader pair, allocates a real descriptor
// set, and calls cmd.bindTexture() for every one of bindings 1-5 (the
// last of which is the one call that exercises
// VulkanCommandList::textureDescriptorMemos_'s own widened size, ADR-
// 0072 D-7's own Accepted Amendment) before a real draw+submit. This
// bypasses Material/RealizedMaterialCandidate entirely -- confirmed
// necessary since Milestone 4 (their own widening) has not landed yet.
TEST_CASE("A Pipeline with sampledTextureBindingCount == 6 (pbr_ibl_normal_map) allocates, binds every one of "
          "bindings 1-6 including bindTexture(6, ...), and draws cleanly",
          "[runtime][gpu][pbr][render][normal_map]") {
  auto rigOpt = setUpPbrTestRig("Atlantis PBR Render GPU Tests (binding-5 normal-map Pipeline)");
  REQUIRE(rigOpt.has_value());
  PbrTestRig& rig = *rigOpt;
  Device& device = *rig.device;

  const auto normalMapVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map.vert.spv");
  const auto normalMapFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map.frag.spv");
  REQUIRE(normalMapVertexSpirv.has_value());
  REQUIRE(normalMapFragmentSpirv.has_value());
  const auto normalMapVertexReflection = loadReflectionMetadata(
      std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map.vert.refl.json");
  REQUIRE(normalMapVertexReflection.isOk());
  const auto normalMapLayout = pbrIblNormalMapLayout(normalMapVertexReflection.value());
  REQUIRE(normalMapLayout.has_value());

  auto pipelineResult = device.createPipeline(
      {.vertexShader = {.spirvWords = normalMapVertexSpirv->data(), .wordCount = normalMapVertexSpirv->size()},
       .fragmentShader = {.spirvWords = normalMapFragmentSpirv->data(), .wordCount = normalMapFragmentSpirv->size()},
       .vertexInputLayout = *normalMapLayout,
       .colorFormat = kColorFormat,
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
       .sampledTextureBindingCount = 6});
  REQUIRE(pipelineResult.isOk());
  std::unique_ptr<Pipeline> pipeline = std::move(pipelineResult.value());

  // binding 2 (environment): a real, minimal 1-mip cube texture -- this
  // test proves binding mechanics, not IBL rendering correctness, so a
  // single mip/uniform color is sufficient.
  constexpr Extent2D kCubeExtent{4, 4};
  constexpr std::size_t kCubeFaceBytes = static_cast<std::size_t>(kCubeExtent.width) * kCubeExtent.height * 8U;  // Rgba16Float
  auto cubeStagingResult =
      device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = kCubeFaceBytes * 6U});
  REQUIRE(cubeStagingResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> cubeStaging = std::move(cubeStagingResult.value());
  std::memset(cubeStaging->mappedData(), 0x00, kCubeFaceBytes * 6U);
  std::vector<atlantis::rhi::SampledTextureUploadRegion> cubeRegions;
  for (std::uint32_t face = 0; face < 6; ++face) {
    cubeRegions.push_back({.bufferOffsetBytes = static_cast<std::size_t>(face) * kCubeFaceBytes,
                            .mipLevel = 0,
                            .arrayLayer = face,
                            .extent = kCubeExtent});
  }
  auto environmentResult = device.createSampledTexture(
      {.extent = kCubeExtent,
       .format = SampledTextureFormat::Rgba16Float,
       .dimension = atlantis::rhi::SampledTextureDimension::TextureCube});
  REQUIRE(environmentResult.isOk());
  std::unique_ptr<atlantis::rhi::SampledTexture> environment = std::move(environmentResult.value());

  // binding 3 (DFG LUT): a real, minimal Rg16Float 2D texture.
  constexpr Extent2D kDfgExtent{4, 4};
  constexpr std::size_t kDfgBytes = static_cast<std::size_t>(kDfgExtent.width) * kDfgExtent.height * 4U;  // Rg16Float
  auto dfgStagingResult = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = kDfgBytes});
  REQUIRE(dfgStagingResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> dfgStaging = std::move(dfgStagingResult.value());
  std::memset(dfgStaging->mappedData(), 0x00, kDfgBytes);
  auto dfgResult = device.createSampledTexture({.extent = kDfgExtent, .format = SampledTextureFormat::Rg16Float});
  REQUIRE(dfgResult.isOk());
  std::unique_ptr<atlantis::rhi::SampledTexture> dfgLut = std::move(dfgResult.value());

  // binding 5 (normal map): a real, minimal Rgba8Unorm 2D texture -- the
  // fixed, flat tangent-space normal (128,128,255) decodes to (0,0,1),
  // matching the geometric normal exactly (no perturbation), which is
  // sufficient for this test's own binding-mechanics-only scope.
  constexpr Extent2D kNormalMapExtent{4, 4};
  constexpr std::size_t kNormalMapBytes =
      static_cast<std::size_t>(kNormalMapExtent.width) * kNormalMapExtent.height * 4U;  // Rgba8Unorm
  auto normalMapStagingResult = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = kNormalMapBytes});
  REQUIRE(normalMapStagingResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> normalMapStaging = std::move(normalMapStagingResult.value());
  {
    auto* bytes = static_cast<std::uint8_t*>(normalMapStaging->mappedData());
    for (std::size_t i = 0; i < kNormalMapBytes; i += 4) {
      bytes[i + 0] = 128;
      bytes[i + 1] = 128;
      bytes[i + 2] = 255;
      bytes[i + 3] = 255;
    }
  }
  auto normalMapResult =
      device.createSampledTexture({.extent = kNormalMapExtent, .format = SampledTextureFormat::Rgba8Unorm});
  REQUIRE(normalMapResult.isOk());
  std::unique_ptr<atlantis::rhi::SampledTexture> normalMap = std::move(normalMapResult.value());

  // binding 4 (shadow map): a real ShadowMap, cleared to maximum depth
  // via an empty shadow-cast pass (zero casters) -- mirrors renderer.cpp's
  // own established "shadowCasterDrawItems empty -> cleared, ShaderRead"
  // pattern exactly, confirmed real by direct reading.
  auto shadowMapResult = device.createShadowMap({.extent = {256, 256}});
  REQUIRE(shadowMapResult.isOk());
  std::unique_ptr<atlantis::rhi::ShadowMap> shadowMap = std::move(shadowMapResult.value());
  auto shadowMapSamplerResult =
      device.createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(shadowMapSamplerResult.isOk());
  std::unique_ptr<atlantis::rhi::Sampler> shadowMapSampler = std::move(shadowMapSamplerResult.value());

  const auto shadowCastVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.spv");
  const auto shadowCastFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.frag.spv");
  REQUIRE(shadowCastVertexSpirv.has_value());
  REQUIRE(shadowCastFragmentSpirv.has_value());
  auto shadowCastVertexReflectionResult =
      loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.refl.json");
  REQUIRE(shadowCastVertexReflectionResult.isOk());
  const auto shadowCastVertexInputLayout = shadowCastVertexLayout(shadowCastVertexReflectionResult.value());
  REQUIRE(shadowCastVertexInputLayout.has_value());

  auto shadowCastPipelineResult = device.createPipeline(
      {.vertexShader = {.spirvWords = shadowCastVertexSpirv->data(), .wordCount = shadowCastVertexSpirv->size()},
       .fragmentShader = {.spirvWords = shadowCastFragmentSpirv->data(),
                           .wordCount = shadowCastFragmentSpirv->size()},
       .vertexInputLayout = *shadowCastVertexInputLayout,
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(float) * 16,
       .sampledTextureBindingCount = 0,
       .hasCameraUniformBinding = true,
       .hasDepthAttachment = true,
       .depthWriteEnabled = true,
       .hasColorAttachment = false});
  REQUIRE(shadowCastPipelineResult.isOk());
  std::unique_ptr<Pipeline> shadowCastPipeline = std::move(shadowCastPipelineResult.value());

  auto shadowLightSpaceBufferResult = device.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = 128});
  REQUIRE(shadowLightSpaceBufferResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> shadowLightSpaceBuffer = std::move(shadowLightSpaceBufferResult.value());

  auto cameraBufferResult = device.createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBufferResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> cameraBuffer = std::move(cameraBufferResult.value());
  const FrameLightingData lighting = oneDirectionalLight(2.0f);
  writeCameraBuffer(*cameraBuffer, kIdentityMatrix, kIdentityMatrix, lighting, CameraWorldPositionData{0, 0, 5, 0});

  auto depthTextureResult = device.createTexture({.extent = kExtent, .format = DepthFormat::D32Sfloat});
  REQUIRE(depthTextureResult.isOk());

  auto offscreenResult = device.createOffscreenTarget({.extent = kExtent, .format = kColorFormat});
  REQUIRE(offscreenResult.isOk());
  auto acquireResult = offscreenResult.value()->acquireTarget();
  REQUIRE(acquireResult.isOk());
  std::unique_ptr<atlantis::rhi::RenderTarget> target = std::move(acquireResult.value());

  auto commandListResult = device.createCommandList();
  REQUIRE(commandListResult.isOk());
  std::unique_ptr<CommandList> commandList = std::move(commandListResult.value());

  atlantis::render_graph::RenderGraphBuilder builder;
  const auto cubeResource = builder.declareResource("normal-map-test-cube-upload");
  const auto cubePass = builder.declarePass("CubeUpload");
  builder.writes(cubePass, cubeResource, atlantis::rhi::ResourceState::TransferDestination);
  builder.setExecute(cubePass, [&cubeStaging, &environment, &cubeRegions](CommandList& cmd) {
    cmd.copyBufferToTexture(*cubeStaging, *environment, cubeRegions);
  });

  const auto dfgResource = builder.declareResource("normal-map-test-dfg-upload");
  const auto dfgPass = builder.declarePass("DfgUpload");
  builder.writes(dfgPass, dfgResource, atlantis::rhi::ResourceState::TransferDestination);
  builder.setExecute(dfgPass, [&dfgStaging, &dfgLut](CommandList& cmd) { cmd.copyBufferToTexture(*dfgStaging, *dfgLut); });

  const auto normalMapResource = builder.declareResource("normal-map-test-normal-map-upload");
  const auto normalMapPass = builder.declarePass("NormalMapUpload");
  builder.writes(normalMapPass, normalMapResource, atlantis::rhi::ResourceState::TransferDestination);
  builder.setExecute(normalMapPass,
                      [&normalMapStaging, &normalMap](CommandList& cmd) { cmd.copyBufferToTexture(*normalMapStaging, *normalMap); });

  const auto shadowResource = builder.declareResource("normal-map-test-shadow");
  const auto shadowPass = builder.declarePass("Shadow");
  builder.writes(shadowPass, shadowResource, atlantis::rhi::ResourceState::DepthAttachmentReadWrite);
  builder.setExecute(shadowPass, [&shadowCastPipeline, &shadowLightSpaceBuffer](CommandList& cmd) {
    cmd.bindPipeline(*shadowCastPipeline);
    cmd.bindUniformBuffer(*shadowLightSpaceBuffer);
    // Zero shadow casters -- this test's own scope is binding mechanics,
    // not a real occluder; the pass still clears/transitions the map.
  });

  const auto drawResource = builder.declareResource("normal-map-test-draw");
  const auto drawDepthResource = builder.declareResource("normal-map-test-draw-depth");
  const auto drawPass = builder.declarePass("Draw");
  builder.reads(drawPass, cubeResource, atlantis::rhi::ResourceState::ShaderRead);
  builder.reads(drawPass, dfgResource, atlantis::rhi::ResourceState::ShaderRead);
  builder.reads(drawPass, normalMapResource, atlantis::rhi::ResourceState::ShaderRead);
  builder.reads(drawPass, shadowResource, atlantis::rhi::ResourceState::ShaderRead);
  builder.writes(drawPass, drawResource, atlantis::rhi::ResourceState::ColorAttachmentOutput);
  builder.writes(drawPass, drawDepthResource, atlantis::rhi::ResourceState::DepthAttachmentReadWrite);
  builder.setExecute(drawPass, [&](CommandList& cmd) {
    cmd.bindPipeline(*pipeline);
    cmd.bindVertexBuffer(rig.mesh.vertexBuffer());
    cmd.bindIndexBuffer(rig.mesh.indexBuffer());
    cmd.bindUniformBuffer(*cameraBuffer);
    cmd.pushConstant(kIdentityMatrix.data(), kIdentityMatrix.size() * sizeof(float));
    cmd.bindTexture(1, *rig.texture, *rig.sampler);
    cmd.bindTexture(2, *environment, *rig.sampler);
    cmd.bindTexture(3, *dfgLut, *rig.sampler);
    cmd.bindTexture(4, *shadowMap, *shadowMapSampler);
    // The one call that exercises textureDescriptorMemos_'s own widened
    // size (ADR-0072 D-7's own Accepted Amendment, Plan 0029 Section
    // P10) -- binding index 5 fails ATLANTIS_CHECK at the pre-Amendment
    // array size regardless of whether the Pipeline/descriptor-set
    // creation above already succeeded.
    cmd.bindTexture(5, *normalMap, *rig.sampler);
    // Plan 0046 Milestone 1 (ADR-0096): the emissive slot, binding 6 -- the
    // call that exercises the memo's widening to 7 (the base-colour
    // texture stands in; this test is binding mechanics only).
    cmd.bindTexture(6, *rig.texture, *rig.sampler);
    cmd.drawIndexed(3);
  });

  auto compileResult = builder.compile();
  REQUIRE(compileResult.isOk());
  const std::vector<atlantis::render_graph::ResourceBinding> bindings{
      {.resource = compileResult.value().resourceAt(0), .sampledTexture = environment.get(),
       .finalState = atlantis::rhi::ResourceState::ShaderRead},
      {.resource = compileResult.value().resourceAt(1), .sampledTexture = dfgLut.get(),
       .finalState = atlantis::rhi::ResourceState::ShaderRead},
      {.resource = compileResult.value().resourceAt(2), .sampledTexture = normalMap.get(),
       .finalState = atlantis::rhi::ResourceState::ShaderRead},
      {.resource = compileResult.value().resourceAt(3), .depthClear = 1.0f, .shadowMap = shadowMap.get()},
      {.resource = compileResult.value().resourceAt(4),
       .target = target.get(),
       .colorClear = atlantis::rhi::ClearColorValue{0.0f, 0.0f, 0.0f, 1.0f},
       .finalState = atlantis::rhi::ResourceState::TransferSource},
      {.resource = compileResult.value().resourceAt(5),
       .depthTexture = depthTextureResult.value().get(),
       .depthClear = 1.0f},
  };
  atlantis::render_graph::execute(compileResult.value(), bindings, *commandList);

  auto submitResult = device.submit(std::move(commandList), *target);
  REQUIRE(submitResult.isOk());
  REQUIRE(device.waitIdle().isOk());
}

// ---------------------------------------------------------------------------
// Plan 0046 Milestone 1 (ADR-0096, Plan 0046 Verification "the 11 materials
// sample their masks"): a synthetic emissive mask -- a 2x1 texture, white
// left texel, black right, sampled Nearest -- scales emissiveFactor per
// pixel. With no light in the frame the emissive term is the whole colour:
// the white half renders exactly as the Runtime's 1x1 white default does
// (factor x 1.0 is the factor), the black half exactly as a zero factor.
// ---------------------------------------------------------------------------

namespace {

// One Rgba8 texture uploaded through a one-pass RenderGraph and waited on,
// the rig's own upload pattern.
[[nodiscard]] std::unique_ptr<atlantis::rhi::SampledTexture> uploadRgba8Texture(Device& device, std::uint32_t width,
                                                                                std::uint32_t height,
                                                                                const std::vector<std::uint8_t>& bytes) {
  auto textureResult = device.createSampledTexture(
      SampledTextureCreateParams{.extent = {width, height}, .format = SampledTextureFormat::Rgba8Unorm});
  REQUIRE(textureResult.isOk());
  auto stagingResult = device.createBuffer({.purpose = BufferPurpose::Staging, .sizeBytes = bytes.size()});
  REQUIRE(stagingResult.isOk());
  std::memcpy(stagingResult.value()->mappedData(), bytes.data(), bytes.size());
  auto commandListResult = device.createCommandList();
  REQUIRE(commandListResult.isOk());
  atlantis::render_graph::RenderGraphBuilder builder;
  const auto resource = builder.declareResource("emissive-mask-upload");
  const auto pass = builder.declarePass("EmissiveMaskUpload");
  builder.writes(pass, resource, atlantis::rhi::ResourceState::TransferDestination);
  builder.setExecute(pass, [&stagingResult, &textureResult](CommandList& cmd) {
    cmd.copyBufferToTexture(*stagingResult.value(), *textureResult.value());
  });
  auto compileResult = builder.compile();
  REQUIRE(compileResult.isOk());
  const std::vector<atlantis::render_graph::ResourceBinding> bindings{
      {.resource = compileResult.value().resourceAt(0),
       .sampledTexture = textureResult.value().get(),
       .finalState = atlantis::rhi::ResourceState::ShaderRead}};
  atlantis::render_graph::execute(compileResult.value(), bindings, *commandListResult.value());
  auto offscreen = device.createOffscreenTarget({.extent = kExtent, .format = kColorFormat});
  REQUIRE(offscreen.isOk());
  auto target = offscreen.value()->acquireTarget();
  REQUIRE(target.isOk());
  REQUIRE(device.submit(std::move(commandListResult.value()), *target.value()).isOk());
  REQUIRE(device.waitIdle().isOk());
  return std::move(textureResult.value());
}

[[nodiscard]] std::array<std::uint8_t, 4> readPixel(const std::vector<std::uint8_t>& rgba8, std::uint32_t x,
                                                     std::uint32_t y) {
  const std::size_t offset = (static_cast<std::size_t>(y) * kExtent.width + x) * 4;
  return {rgba8[offset], rgba8[offset + 1], rgba8[offset + 2], rgba8[offset + 3]};
}

}  // namespace

TEST_CASE("Emissive texture (ADR-0096): a synthetic mask scales emissiveFactor per pixel -- white is the factor "
          "exactly (the 1x1 default's result), black is a zero factor",
          "[runtime][gpu][pbr][render][emissive]") {
  auto rigOpt = setUpPbrTestRig("Atlantis PBR Render GPU Tests (emissive mask)");
  REQUIRE(rigOpt.has_value());
  PbrTestRig& rig = *rigOpt;

  // The Runtime's own default, created and uploaded by the function the
  // Runtime and every PBR fixture call.
  auto defaultCommandList = rig.device->createCommandList();
  REQUIRE(defaultCommandList.isOk());
  auto defaultResult = atlantis::runtime::createDefaultEmissiveTexture(*rig.device, *defaultCommandList.value());
  REQUIRE(defaultResult.isOk());
  {
    auto offscreen = rig.device->createOffscreenTarget({.extent = kExtent, .format = kColorFormat});
    REQUIRE(offscreen.isOk());
    auto target = offscreen.value()->acquireTarget();
    REQUIRE(target.isOk());
    REQUIRE(rig.device->submit(std::move(defaultCommandList.value()), *target.value()).isOk());
    REQUIRE(rig.device->waitIdle().isOk());
  }
  const std::unique_ptr<atlantis::rhi::SampledTexture> defaultEmissive = std::move(defaultResult.value().texture);
  CHECK(defaultEmissive->mipLevelCount() == 1);

  // Left texel white, right texel black; u = x + 0.5 across the triangle.
  const std::unique_ptr<atlantis::rhi::SampledTexture> mask =
      uploadRgba8Texture(*rig.device, 2, 1, {255, 255, 255, 255, 0, 0, 0, 255});
  auto nearestResult =
      rig.device->createSampler(SamplerCreateParams{.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  REQUIRE(nearestResult.isOk());
  const std::unique_ptr<atlantis::rhi::Sampler> nearest = std::move(nearestResult.value());

  auto cameraBufferResult =
      rig.device->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBufferResult.isOk());
  std::unique_ptr<atlantis::rhi::Buffer> cameraBuffer = std::move(cameraBufferResult.value());
  writeCameraBuffer(*cameraBuffer, kIdentityMatrix, kIdentityMatrix, FrameLightingData{},
                    CameraWorldPositionData{0, 0, 5, 0});

  const auto makeMaterial = [&](std::array<float, 3> emissiveFactor,
                                const atlantis::rhi::SampledTexture& emissiveTexture) -> Material {
    auto materialResult = createMaterial(
        *rig.device,
        {.vertexShader = {.spirvWords = rig.pbrVertexSpirv.data(), .wordCount = rig.pbrVertexSpirv.size()},
         .fragmentShader = {.spirvWords = rig.pbrFragmentSpirv.data(), .wordCount = rig.pbrFragmentSpirv.size()},
         .vertexInputLayout = rig.pbrLayout,
         .colorFormat = HdrFormat::Rgba16Float,
         .depthFormat = DepthFormat::D32Sfloat,
         .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
         .sampledTextureBindingCount = 3},
        rig.texture.get(), nearest.get(), MaterialPushConstantLayout::PbrDirectLit,
        std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, 0.0f, 0.5f, atlantis::renderer::MaterialEnvironmentBinding::None,
        /*normalMapTexture=*/nullptr, 0.0f, 0.0f, std::array<float, 3>{0.0f, 0.0f, 0.0f}, 0.0f, 0.0f, 0.0f,
        emissiveFactor, atlantis::renderer::MaterialAlphaMode::Opaque, 0.0f, &emissiveTexture);
    REQUIRE(materialResult.isOk());
    return std::move(materialResult.value());
  };
  const std::array<float, 3> kFactor{0.75f, 0.5f, 0.25f};
  Material masked = makeMaterial(kFactor, *mask);
  Material factorOnly = makeMaterial(kFactor, *defaultEmissive);
  Material unlit = makeMaterial({0.0f, 0.0f, 0.0f}, *defaultEmissive);

  const auto render = [&](Material& material) {
    DrawItem item;
    item.mesh = &rig.mesh;
    item.material = &material;
    item.objectToWorld = kIdentityMatrix;
    auto pixels = renderOneFrame(*rig.device, *cameraBuffer, {item});
    REQUIRE(pixels.has_value());
    return std::move(*pixels);
  };
  const std::vector<std::uint8_t> maskedPixels = render(masked);
  const std::vector<std::uint8_t> factorPixels = render(factorOnly);
  const std::vector<std::uint8_t> unlitPixels = render(unlit);

  // Row 32 is the triangle's mid-height (x in [-0.25, 0.25], columns 24-40);
  // column 27 samples the white texel, column 37 the black one.
  constexpr std::uint32_t kRow = 32;
  const auto whiteSide = readPixel(maskedPixels, 27, kRow);
  const auto blackSide = readPixel(maskedPixels, 37, kRow);
  INFO("white side " << int(whiteSide[0]) << "," << int(whiteSide[1]) << "," << int(whiteSide[2]) << "; black side "
                     << int(blackSide[0]) << "," << int(blackSide[1]) << "," << int(blackSide[2]));
  CHECK(whiteSide[0] > whiteSide[1]);  // the factor's own hue survives: 0.75 > 0.5 > 0.25
  CHECK(whiteSide[1] > whiteSide[2]);
  CHECK(whiteSide == readPixel(factorPixels, 27, kRow));   // white x factor == the default's factor x 1.0
  CHECK(blackSide == readPixel(unlitPixels, 37, kRow));    // black x factor == no emissive at all
  CHECK(readPixel(factorPixels, 37, kRow) == readPixel(factorPixels, 27, kRow));  // the default is uniform
  CHECK(blackSide != whiteSide);
}

TEST_CASE("Spec 0217: PremultipliedAlpha preserves clear-glass specular over straight AlphaBlend",
          "[runtime][gpu][pbr][spec0217]") {
  auto rigOpt = setUpPbrTestRig("Atlantis Spec 0217 clear-glass specular");
  REQUIRE(rigOpt.has_value());
  auto& rig = *rigOpt;

  const auto defaultTex = uploadRgba8Texture(*rig.device, 1, 1, {255, 255, 255, 255});
  const std::array<atlantis::rhi::SpecializationConstant, 1> premultSpec = {
      atlantis::rhi::SpecializationConstant{.constantId = 1U, .value = 1U}};
  const auto makeGlass = [&](atlantis::rhi::ColorBlendMode blendMode,
                             std::span<const atlantis::rhi::SpecializationConstant> spec) -> Material {
    auto mat = createMaterial(
        *rig.device,
        {.vertexShader = {.spirvWords = rig.pbrVertexSpirv.data(), .wordCount = rig.pbrVertexSpirv.size()},
         .fragmentShader = {.spirvWords = rig.pbrFragmentSpirv.data(), .wordCount = rig.pbrFragmentSpirv.size()},
         .vertexInputLayout = rig.pbrLayout,
         .colorFormat = HdrFormat::Rgba16Float,
         .depthFormat = DepthFormat::D32Sfloat,
         .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
         .sampledTextureBindingCount = 3,
         .depthWriteEnabled = false,
         .colorBlendMode = blendMode,
         .cullMode = atlantis::rhi::CullMode::None,
         .fragmentSpecializationConstants = spec},
        rig.texture.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
        {1.0f, 1.0f, 1.0f, 0.06f}, 0.0f, 0.35f, atlantis::renderer::MaterialEnvironmentBinding::None,
        nullptr, 0.0f, 0.0f, {}, 0.0f, 0.0f, 0.0f, {}, atlantis::renderer::MaterialAlphaMode::Blend, 0.0f, defaultTex.get());
    REQUIRE(mat.isOk());
    return std::move(mat.value());
  };

  Material straight = makeGlass(atlantis::rhi::ColorBlendMode::AlphaBlend, {});
  Material premult = makeGlass(atlantis::rhi::ColorBlendMode::PremultipliedAlpha, premultSpec);

  auto cameraBuffer = rig.device->createBuffer(
      {.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBuffer.isOk());
  // Light directly aligned with V=(0,0,1) and N=(0,0,1) produces a strong specular peak below ACES saturation.
  const FrameLightingData lighting = oneDirectionalLight(1.0f);
  writeCameraBuffer(*cameraBuffer.value(), kIdentityMatrix, kIdentityMatrix, lighting,
                    CameraWorldPositionData{0.0f, 0.0f, 5.0f, 0.0f});

  const auto render = [&](Material& mat) {
    DrawItem item;
    item.mesh = &rig.mesh;
    item.material = &mat;
    item.objectToWorld = kIdentityMatrix;
    auto px = renderOneFrame(*rig.device, *cameraBuffer.value(), {item}, kColorFormat, 0.0f,
                             std::array<float, 3>{0.0f, 0.0f, 5.0f});
    REQUIRE(px.has_value());
    return std::move(*px);
  };
  const auto straightPx = render(straight);
  const auto premultPx = render(premult);

  const auto cStraight = readPixel(straightPx, 32, 32);
  const auto cPremult = readPixel(premultPx, 32, 32);
  INFO("straight=(" << int(cStraight[0]) << "," << int(cStraight[1]) << "," << int(cStraight[2])
                    << ") premult=(" << int(cPremult[0]) << "," << int(cPremult[1]) << "," << int(cPremult[2]) << ")");
  CHECK(cPremult[0] > cStraight[0] + 40);
  CHECK(cPremult[1] > cStraight[1] + 40);
  CHECK(cPremult[2] > cStraight[2] + 40);
  for (std::size_t i = 0; i < premultPx.size(); i += 4) {
    CHECK(premultPx[i + 0] >= straightPx[i + 0]);
    CHECK(premultPx[i + 1] >= straightPx[i + 1]);
    CHECK(premultPx[i + 2] >= straightPx[i + 2]);
  }
}

TEST_CASE("Spec 0217: CullMode::Back keeps CCW front faces under perspective projection and culls reversed winding",
          "[runtime][gpu][pbr][spec0217]") {
  auto rigOpt = setUpPbrTestRig("Atlantis Spec 0217 cull winding");
  REQUIRE(rigOpt.has_value());
  auto& rig = *rigOpt;

  const auto defaultTex = uploadRgba8Texture(*rig.device, 1, 1, {255, 255, 255, 255});
  constexpr Vertex kQuadVerts[4] = {
      {{-0.5f, -0.5f, 0.0f}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.5f, -0.5f, 0.0f}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.5f, 0.5f, 0.0f}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-0.5f, 0.5f, 0.0f}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  };
  constexpr std::uint16_t kCcwIndices[6] = {0, 1, 2, 0, 2, 3};
  constexpr std::uint16_t kCwIndices[6] = {0, 2, 1, 0, 3, 2};
  auto ccwMesh = createMesh(*rig.device, meshPositionLayout(), kQuadVerts, sizeof(kQuadVerts), kCcwIndices, 6);
  auto cwMesh = createMesh(*rig.device, meshPositionLayout(), kQuadVerts, sizeof(kQuadVerts), kCwIndices, 6);
  REQUIRE((ccwMesh.isOk() && cwMesh.isOk()));

  const std::array<atlantis::rhi::SpecializationConstant, 1> premultSpec = {
      atlantis::rhi::SpecializationConstant{.constantId = 1U, .value = 1U}};
  const auto makeMat = [&](atlantis::rhi::CullMode cull) -> Material {
    auto mat = createMaterial(
        *rig.device,
        {.vertexShader = {.spirvWords = rig.pbrVertexSpirv.data(), .wordCount = rig.pbrVertexSpirv.size()},
         .fragmentShader = {.spirvWords = rig.pbrFragmentSpirv.data(), .wordCount = rig.pbrFragmentSpirv.size()},
         .vertexInputLayout = rig.pbrLayout,
         .colorFormat = HdrFormat::Rgba16Float,
         .depthFormat = DepthFormat::D32Sfloat,
         .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
         .sampledTextureBindingCount = 3,
         .depthWriteEnabled = false,
         .colorBlendMode = atlantis::rhi::ColorBlendMode::PremultipliedAlpha,
         .cullMode = cull,
         .fragmentSpecializationConstants = premultSpec},
        rig.texture.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
        {1.0f, 1.0f, 1.0f, 0.5f}, 0.0f, 0.5f, atlantis::renderer::MaterialEnvironmentBinding::None,
        nullptr, 0.0f, 0.0f, {}, 0.0f, 0.0f, 0.0f, {0.8f, 0.2f, 0.1f}, atlantis::renderer::MaterialAlphaMode::Blend, 0.0f,
        defaultTex.get());
    REQUIRE(mat.isOk());
    return std::move(mat.value());
  };

  Material backCulled = makeMat(atlantis::rhi::CullMode::Back);
  Material unculled = makeMat(atlantis::rhi::CullMode::None);

  auto cameraBuffer = rig.device->createBuffer(
      {.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBuffer.isOk());
  // Real Atlantis perspective projection (Y flipped, right-handed) looking along -Z from (0,0,2).
  const auto projection = atlantis::runtime::perspectiveMatrix(1.0f, 1.0f, 0.1f, 100.0f);
  std::array<float, 16> view = kIdentityMatrix;
  view[14] = -2.0f;
  writeCameraBuffer(*cameraBuffer.value(), view, projection, FrameLightingData{},
                    CameraWorldPositionData{0.0f, 0.0f, 2.0f, 0.0f});

  const auto render = [&](Mesh& mesh, Material& mat) {
    DrawItem item;
    item.mesh = &mesh;
    item.material = &mat;
    item.objectToWorld = kIdentityMatrix;
    auto px = renderOneFrame(*rig.device, *cameraBuffer.value(), {item}, kColorFormat, 0.0f,
                             std::array<float, 3>{0.0f, 0.0f, 2.0f});
    REQUIRE(px.has_value());
    return std::move(*px);
  };
  const auto bg = readPixel(render(ccwMesh.value(), backCulled), 0, 0);
  const auto backCcw = readPixel(render(ccwMesh.value(), backCulled), 32, 32);
  const auto backCw = readPixel(render(cwMesh.value(), backCulled), 32, 32);
  const auto noneCcw = readPixel(render(ccwMesh.value(), unculled), 32, 32);
  const auto noneCw = readPixel(render(cwMesh.value(), unculled), 32, 32);
  INFO("bg=(" << int(bg[0]) << "," << int(bg[1]) << "," << int(bg[2]) << ")"
              << " backCcw=(" << int(backCcw[0]) << "," << int(backCcw[1]) << "," << int(backCcw[2]) << ")"
              << " backCw=(" << int(backCw[0]) << "," << int(backCw[1]) << "," << int(backCw[2]) << ")");
  CHECK(backCcw[0] > bg[0] + 40);
  CHECK(backCw == bg);
  CHECK(noneCcw[0] > bg[0] + 40);
  CHECK(noneCw[0] > bg[0] + 40);
}

TEST_CASE("Spec 0217: premultiplied alpha=0 Blend quad adds zero height-fog in-scattering",
          "[runtime][gpu][pbr][spec0217]") {
  auto rigOpt = setUpPbrTestRig("Atlantis Spec 0217 fog conservation");
  REQUIRE(rigOpt.has_value());
  auto& rig = *rigOpt;

  const auto defaultTex = uploadRgba8Texture(*rig.device, 1, 1, {255, 255, 255, 255});
  const std::array<atlantis::rhi::SpecializationConstant, 1> premultSpec = {
      atlantis::rhi::SpecializationConstant{.constantId = 1U, .value = 1U}};
  auto clearMat = createMaterial(
      *rig.device,
      {.vertexShader = {.spirvWords = rig.pbrVertexSpirv.data(), .wordCount = rig.pbrVertexSpirv.size()},
       .fragmentShader = {.spirvWords = rig.pbrFragmentSpirv.data(), .wordCount = rig.pbrFragmentSpirv.size()},
       .vertexInputLayout = rig.pbrLayout,
       .colorFormat = HdrFormat::Rgba16Float,
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
       .sampledTextureBindingCount = 3,
       .depthWriteEnabled = false,
       .colorBlendMode = atlantis::rhi::ColorBlendMode::PremultipliedAlpha,
       .cullMode = atlantis::rhi::CullMode::None,
       .fragmentSpecializationConstants = premultSpec},
      rig.texture.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
      {1.0f, 1.0f, 1.0f, 0.0f}, 0.0f, 1.0f, atlantis::renderer::MaterialEnvironmentBinding::None,
      nullptr, 0.0f, 0.0f, {}, 0.0f, 0.0f, 0.0f, {0.0f, 0.0f, 0.0f}, atlantis::renderer::MaterialAlphaMode::Blend, 0.0f,
      defaultTex.get());
  REQUIRE(clearMat.isOk());

  auto cameraBuffer = rig.device->createBuffer(
      {.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBuffer.isOk());
  writeCameraBuffer(*cameraBuffer.value(), kIdentityMatrix, kIdentityMatrix, FrameLightingData{},
                    CameraWorldPositionData{0.0f, 0.0f, 5.0f, 0.0f});
  // Strong bright fog so un-premultiplied in-scattering would clearly light up the alpha=0 triangle.
  const atlantis::runtime::FogData fogOn{
      .color = {1.0f, 0.8f, 0.4f}, .density = 0.5f, .height = 0.0f, .heightFalloff = 0.0f, .maxOpacity = 1.0f};
  std::memcpy(static_cast<std::byte*>(cameraBuffer.value()->mappedData()) +
                  atlantis::runtime::kCameraUniformFogOffsetBytes,
              &fogOn, sizeof(fogOn));

  const auto emptyPx = renderOneFrame(*rig.device, *cameraBuffer.value(), {}, kColorFormat, 0.0f,
                                      std::array<float, 3>{0.0f, 0.0f, 5.0f});
  DrawItem item;
  item.mesh = &rig.mesh;
  item.material = &clearMat.value();
  item.objectToWorld = kIdentityMatrix;
  const auto quadPx = renderOneFrame(*rig.device, *cameraBuffer.value(), {item}, kColorFormat, 0.0f,
                                     std::array<float, 3>{0.0f, 0.0f, 5.0f});
  REQUIRE((emptyPx.has_value() && quadPx.has_value()));

  int maxDiff = 0;
  for (std::size_t i = 0; i < emptyPx->size(); i += 4) {
    for (std::size_t c = 0; c < 3; ++c) {
      maxDiff = std::max(maxDiff, std::abs(int((*quadPx)[i + c]) - int((*emptyPx)[i + c])));
    }
  }
  INFO("max RGB diff with alpha=0 fogged quad vs empty = " << maxDiff);
  CHECK(maxDiff <= 1);
}

TEST_CASE("Spec 0220: output_transform kApplyLens vignette, chromatic aberration, and off-path invariance",
          "[runtime][gpu][pbr][spec0220]") {
  auto rigOpt = setUpPbrTestRig("Atlantis Spec 0220 lens output_transform");
  REQUIRE(rigOpt.has_value());
  auto& rig = *rigOpt;

  const auto outDir = std::string(ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_UNORM_SHADER_DIR);
  const auto outVert = loadSpirvFile(outDir + "/output_transform_unorm.vert.spv");
  const auto outFrag = loadSpirvFile(outDir + "/output_transform_unorm.frag.spv");
  auto outRefl = loadReflectionMetadata(outDir + "/output_transform_unorm.vert.refl.json");
  REQUIRE((outVert.has_value() && outFrag.has_value() && outRefl.isOk()));
  const auto outLayout = outputTransformVertexLayout(outRefl.value());
  REQUIRE(outLayout.has_value());

  const std::array<atlantis::rhi::SpecializationConstant, 2> lensOffSpec = {
      atlantis::rhi::SpecializationConstant{.constantId = 0, .value = 1U},
      atlantis::rhi::SpecializationConstant{.constantId = 2, .value = 0U},
  };
  const std::array<atlantis::rhi::SpecializationConstant, 2> lensOnSpec = {
      atlantis::rhi::SpecializationConstant{.constantId = 0, .value = 1U},
      atlantis::rhi::SpecializationConstant{.constantId = 2, .value = 1U},
  };
  auto offPipeRes = rig.device->createPipeline({
      .vertexShader = {outVert->data(), outVert->size()},
      .fragmentShader = {outFrag->data(), outFrag->size()},
      .vertexInputLayout = *outLayout,
      .colorFormat = kColorFormat,
      .pushConstantSizeBytes = 32U,
      .sampledTextureBindingCount = 1,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .fragmentSpecializationConstants = lensOffSpec,
  });
  auto onPipeRes = rig.device->createPipeline({
      .vertexShader = {outVert->data(), outVert->size()},
      .fragmentShader = {outFrag->data(), outFrag->size()},
      .vertexInputLayout = *outLayout,
      .colorFormat = kColorFormat,
      .pushConstantSizeBytes = 32U,
      .sampledTextureBindingCount = 1,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .fragmentSpecializationConstants = lensOnSpec,
  });
  REQUIRE((offPipeRes.isOk() && onPipeRes.isOk()));

  auto samplerRes = rig.device->createSampler({.filter = Filter::Linear, .addressMode = AddressMode::ClampToEdge});
  auto hdrRes = rig.device->createHdrColorTarget({.extent = kExtent, .format = HdrFormat::Rgba16Float});
  auto targetRes = rig.device->createOffscreenTarget({.extent = kExtent, .format = kColorFormat});
  auto depthRes = rig.device->createTexture({.extent = kExtent, .format = DepthFormat::D32Sfloat});
  auto shadowMapRes = rig.device->createShadowMap({.extent = {1024, 1024}});
  auto shadowSampRes = rig.device->createSampler({.filter = Filter::Nearest, .addressMode = AddressMode::ClampToEdge});
  auto shadowBufRes = rig.device->createBuffer(
      {.purpose = BufferPurpose::Uniform, .sizeBytes = sizeof(float) * 32});
  auto camBufRes = rig.device->createBuffer(
      {.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  auto rbRes = rig.device->createBuffer(
      {.purpose = BufferPurpose::Readback,
       .sizeBytes = static_cast<std::size_t>(kExtent.width) * kExtent.height * 4});
  REQUIRE((samplerRes.isOk() && hdrRes.isOk() && targetRes.isOk() && depthRes.isOk() && shadowMapRes.isOk() &&
           shadowSampRes.isOk() && shadowBufRes.isOk() && camBufRes.isOk() && rbRes.isOk()));
  writeCameraBuffer(*camBufRes.value(), kIdentityMatrix, kIdentityMatrix, FrameLightingData{},
                    CameraWorldPositionData{0.0f, 0.0f, 5.0f, 0.0f});

  const auto shadowVert =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.spv");
  const auto shadowFrag =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.frag.spv");
  auto shadowRefl =
      loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.refl.json");
  REQUIRE((shadowVert.has_value() && shadowFrag.has_value() && shadowRefl.isOk()));
  auto shadowPipeRes = rig.device->createPipeline({
      .vertexShader = {shadowVert->data(), shadowVert->size()},
      .fragmentShader = {shadowFrag->data(), shadowFrag->size()},
      .vertexInputLayout = *shadowCastVertexLayout(shadowRefl.value()),
      .depthFormat = DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = sizeof(float) * 16,
      .sampledTextureBindingCount = 0,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .hasColorAttachment = false,
  });
  REQUIRE(shadowPipeRes.isOk());

  constexpr float kTriVerts[6] = {-1.0f, -1.0f, 3.0f, -1.0f, -1.0f, 3.0f};
  constexpr std::uint16_t kTriIdx[3] = {0, 1, 2};
  auto fsVb = rig.device->createBuffer({.purpose = BufferPurpose::Vertex, .sizeBytes = sizeof(kTriVerts)});
  auto fsIb = rig.device->createBuffer({.purpose = BufferPurpose::Index, .sizeBytes = sizeof(kTriIdx)});
  REQUIRE((fsVb.isOk() && fsIb.isOk()));
  std::memcpy(fsVb.value()->mappedData(), kTriVerts, sizeof(kTriVerts));
  std::memcpy(fsIb.value()->mappedData(), kTriIdx, sizeof(kTriIdx));

  const auto run = [&](atlantis::rhi::Pipeline& outPipe, const std::vector<DrawItem>& items,
                       const atlantis::renderer::LensOutput* lens) {
    auto cmdRes = rig.device->createCommandList();
    REQUIRE(cmdRes.isOk());
    auto targetAttach = targetRes.value()->acquireTarget();
    REQUIRE(targetAttach.isOk());
    Renderer renderer;
    renderer.drawFrame(*cmdRes.value(), atlantis::renderer::FrameRenderParams{
        .colorTarget = *targetAttach.value(),
        .depthTarget = *depthRes.value(),
        .cameraUniformBuffer = *camBufRes.value(),
        .drawItems = items,
        .finalColorState = atlantis::rhi::ResourceState::TransferSource,
        .hdrColorTarget = *hdrRes.value(),
        .fullscreenTriangleVertexBuffer = *fsVb.value(),
        .fullscreenTriangleIndexBuffer = *fsIb.value(),
        .outputTransformPipeline = outPipe,
        .outputTransformSampler = *samplerRes.value(),
        .outputTransformExposureCompensationEv = 0.0f,
        .shadowMap = *shadowMapRes.value(),
        .shadowMapSampler = *shadowSampRes.value(),
        .shadowCastPipeline = *shadowPipeRes.value(),
        .shadowLightSpaceBuffer = *shadowBufRes.value(),
        .cameraWorldPosition = std::array<float, 3>{0.0f, 0.0f, 5.0f},
        .lens = lens,
        .blackSkyBackground = true,
    });
    atlantis::render_graph::RenderGraphBuilder cb;
    const auto cr = cb.declareResource("copy");
    const auto cp = cb.declarePass("copy");
    cb.writes(cp, cr, atlantis::rhi::ResourceState::TransferSource);
    cb.setExecute(cp, [&](CommandList& cmd) { cmd.copyRenderTargetToBuffer(*targetAttach.value(), *rbRes.value()); });
    auto comp = cb.compile();
    REQUIRE(comp.isOk());
    atlantis::render_graph::execute(
        comp.value(),
        {{.resource = comp.value().resourceAt(0),
          .target = targetAttach.value().get(),
          .incomingState = atlantis::rhi::ResourceState::TransferSource}},
        *cmdRes.value());
    REQUIRE(rig.device->submit(std::move(cmdRes.value()), *targetAttach.value()).isOk());
    REQUIRE(rig.device->waitIdle().isOk());
    const auto* ptr = static_cast<const std::uint8_t*>(rbRes.value()->mappedData());
    return std::vector<std::uint8_t>(ptr, ptr + static_cast<std::size_t>(kExtent.width) * kExtent.height * 4);
  };

  // Full-screen flat emissive (1,1,1) quad -> exposed=1.0 -> center sRGB(0.5)*255, corner sRGB(0.7192/1.7192)*255.
  constexpr Vertex kFullQuad[4] = {
      {{-1.0f, -1.0f, 0.0f}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{1.0f, -1.0f, 0.0f}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{1.0f, 1.0f, 0.0f}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{-1.0f, 1.0f, 0.0f}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  };
  constexpr std::uint16_t kFullIdx[6] = {0, 1, 2, 0, 2, 3};
  auto fullMesh = createMesh(*rig.device, meshPositionLayout(), kFullQuad, sizeof(kFullQuad), kFullIdx, 6);
  // Half-screen white bar on right edge for CA R-vs-B fringe test.
  constexpr Vertex kEdgeQuad[4] = {
      {{0.75f, -1.0f, 0.0f}, {0.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{1.0f, -1.0f, 0.0f}, {1.0f, 0.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{1.0f, 1.0f, 0.0f}, {1.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
      {{0.75f, 1.0f, 0.0f}, {0.0f, 1.0f}, {0.0f, 0.0f, 1.0f}, {1.0f, 0.0f, 0.0f, 1.0f}},
  };
  auto edgeMesh = createMesh(*rig.device, meshPositionLayout(), kEdgeQuad, sizeof(kEdgeQuad), kFullIdx, 6);
  auto whiteTex = uploadRgba8Texture(*rig.device, 1, 1, {255, 255, 255, 255});
  auto flatMat = createMaterial(
      *rig.device,
      {.vertexShader = {rig.pbrVertexSpirv.data(), rig.pbrVertexSpirv.size()},
       .fragmentShader = {rig.pbrFragmentSpirv.data(), rig.pbrFragmentSpirv.size()},
       .vertexInputLayout = rig.pbrLayout,
       .colorFormat = HdrFormat::Rgba16Float,
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
       .sampledTextureBindingCount = 3},
      rig.texture.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
      {0.0f, 0.0f, 0.0f, 1.0f}, 0.0f, 1.0f, atlantis::renderer::MaterialEnvironmentBinding::None,
      nullptr, 0.0f, 0.0f, {}, 0.0f, 0.0f, 0.0f, {1.0f, 1.0f, 1.0f}, atlantis::renderer::MaterialAlphaMode::Opaque, 0.0f,
      whiteTex.get());
  REQUIRE((fullMesh.isOk() && edgeMesh.isOk() && flatMat.isOk()));

  DrawItem fullItem{.mesh = &fullMesh.value(), .material = &flatMat.value(), .objectToWorld = kIdentityMatrix};
  DrawItem edgeItem{.mesh = &edgeMesh.value(), .material = &flatMat.value(), .objectToWorld = kIdentityMatrix};

  // Off-path byte-identical check: kApplyLens=0 vs kApplyLens=1 with zero lens.
  const auto offPx = run(*offPipeRes.value(), {fullItem}, nullptr);
  const auto zeroLensPx = run(*onPipeRes.value(), {fullItem}, nullptr);
  CHECK(offPx == zeroLensPx);

  // Analytic vignette check: intensity=0.25, smoothness=0.2, roundness=1, rounded=0.
  const atlantis::renderer::LensOutput vigOnly{.vignetteIntensity = 0.25f, .vignetteSmoothness = 0.2f,
                                               .vignetteRoundness = 1.0f, .vignetteRounded = false,
                                               .chromaticAberrationIntensity = 0.0f};
  const auto vigPx = run(*onPipeRes.value(), {fullItem}, &vigOnly);
  const auto toSrgb8 = [](float v) {
    return static_cast<int>(std::lround((v <= 0.0031308f ? v * 12.92f : 1.055f * std::pow(v, 1.0f / 2.4f) - 0.055f) *
                                        255.0f));
  };
  const int expCenter = toSrgb8(0.5f);
  const int expCorner = toSrgb8(0.7192f / 1.7192f);
  const auto cCenter = readPixel(vigPx, kExtent.width / 2, kExtent.height / 2);
  const auto cCorner = readPixel(vigPx, 0, 0);
  INFO("center=(" << int(cCenter[0]) << ") exp=" << expCenter << " corner=(" << int(cCorner[0])
                  << ") exp=" << expCorner);
  CHECK(std::abs(int(cCenter[0]) - expCenter) <= 1);
  CHECK(std::abs(int(cCorner[0]) - expCorner) <= 1);

  // CA R-vs-B fringe check near the right edge.
  const atlantis::renderer::LensOutput caOnly{.vignetteIntensity = 0.0f, .vignetteSmoothness = 0.2f,
                                              .vignetteRoundness = 1.0f, .vignetteRounded = false,
                                              .chromaticAberrationIntensity = 1.0f};
  const auto edgeOff = run(*offPipeRes.value(), {edgeItem}, nullptr);
  const auto edgeCa = run(*onPipeRes.value(), {edgeItem}, &caOnly);
  int maxRbOff = 0;
  int maxRbCa = 0;
  for (std::size_t i = 0; i < edgeCa.size(); i += 4) {
    maxRbOff = std::max(maxRbOff, std::abs(int(edgeOff[i]) - int(edgeOff[i + 2])));
    maxRbCa = std::max(maxRbCa, std::abs(int(edgeCa[i]) - int(edgeCa[i + 2])));
  }
  INFO("edge max|R-B| off=" << maxRbOff << " ca=" << maxRbCa);
  CHECK(maxRbOff == 0);
  CHECK(maxRbCa > 20);
}

TEST_CASE("Spec 0236 Burley DisneyDiffuse fixes partial-metallic double attenuation and matches analytic BRDF",
          "[runtime][gpu][pbr][spec0236]") {
  auto rigOpt = setUpPbrTestRig("Atlantis Spec 0236 DisneyDiffuse GPU Tests");
  REQUIRE(rigOpt.has_value());
  PbrTestRig& rig = *rigOpt;

  auto whiteTex = uploadRgba8Texture(*rig.device, 1, 1, {255, 255, 255, 255});
  auto blackTex = uploadRgba8Texture(*rig.device, 1, 1, {0, 0, 0, 255});
  REQUIRE((whiteTex != nullptr && blackTex != nullptr));

  auto makeMat = [&](float metallic, float roughness) {
    auto res = createMaterial(
        *rig.device,
        {.vertexShader = {rig.pbrVertexSpirv.data(), rig.pbrVertexSpirv.size()},
         .fragmentShader = {rig.pbrFragmentSpirv.data(), rig.pbrFragmentSpirv.size()},
         .vertexInputLayout = rig.pbrLayout,
         .colorFormat = HdrFormat::Rgba16Float,
         .depthFormat = DepthFormat::D32Sfloat,
         .pushConstantSizeBytes = sizeof(atlantis::renderer::PbrPushConstants),
         .sampledTextureBindingCount = 3},
        whiteTex.get(), rig.sampler.get(), MaterialPushConstantLayout::PbrDirectLit,
        std::array<float, 4>{1.0f, 1.0f, 1.0f, 1.0f}, metallic, roughness,
        atlantis::renderer::MaterialEnvironmentBinding::None, nullptr, 0.0f, 0.0f, {}, 0.0f, 0.0f, 0.0f,
        std::array<float, 3>{0.0f, 0.0f, 0.0f}, atlantis::renderer::MaterialAlphaMode::Opaque, 0.0f, blackTex.get());
    REQUIRE(res.isOk());
    return std::move(res.value());
  };

  auto cameraBufferRes = rig.device->createBuffer(
      {.purpose = BufferPurpose::Uniform, .sizeBytes = atlantis::runtime::kCameraUniformBufferSizeBytes});
  REQUIRE(cameraBufferRes.isOk());
  auto& cameraBuffer = *cameraBufferRes.value();

  const auto toSrgb8 = [](float hdr) {
    const float tm = hdr / (hdr + 1.0f);
    const float s = tm <= 0.0031308f ? tm * 12.92f : 1.055f * std::pow(tm, 1.0f / 2.4f) - 0.055f;
    return static_cast<int>(std::lround(std::clamp(s, 0.0f, 1.0f) * 255.0f));
  };

  // Normal incidence (N = V = L = (0,0,1)), r = 1.0 (alpha = 1.0), m = 0.5, intensity = 3.0.
  // Exact DisneyDiffuse: (1 - m) / (1.03571 * pi); GGX spec: f0 / (4 * pi) with f0 = 0.52.
  // Legacy double-(1-m) bug would produce sRGB8 ~121 instead of ~163.
  const FrameLightingData normalLight = oneDirectionalLight(3.0f);
  writeCameraBuffer(cameraBuffer, kIdentityMatrix, kIdentityMatrix, normalLight, CameraWorldPositionData{0, 0, 5, 0});
  auto halfMetal = makeMat(0.5f, 1.0f);
  DrawItem item{.mesh = &rig.mesh, .material = &halfMetal, .objectToWorld = kIdentityMatrix};
  auto halfPx = renderOneFrame(*rig.device, cameraBuffer, {item});
  REQUIRE(halfPx.has_value());
  const auto centerHalf = readCenterPixel(*halfPx, kExtent.width, kExtent.height);
  constexpr float kPiF = 3.14159265358979323846f;
  const float expectedHalfHdr = 3.0f * (0.5f / (1.03571f * kPiF) + 0.52f / (4.0f * kPiF));
  const int expectedHalfSrgb = toSrgb8(expectedHalfHdr);
  INFO("halfMetal center=" << int(centerHalf[0]) << " expected=" << expectedHalfSrgb);
  CHECK(std::abs(int(centerHalf[0]) - expectedHalfSrgb) <= 2);

  // Oblique light (N=(0,0,1), V=(0,0,1), L=(0.95, 0, 0.31225)): rough dielectric retro-reflection
  // under DisneyDiffuse exceeds smooth dielectric diffuse (fd90(r=0.95) > 1.0 vs fd90(r=0.05) < 1.0).
  FrameLightingData obliqueLight = oneDirectionalLight(4.0f);
  obliqueLight.directionalLights[0].direction[0] = -0.95f;
  obliqueLight.directionalLights[0].direction[1] = 0.0f;
  obliqueLight.directionalLights[0].direction[2] = -0.3122499f;
  writeCameraBuffer(cameraBuffer, kIdentityMatrix, kIdentityMatrix, obliqueLight, CameraWorldPositionData{0, 0, 5, 0});
  auto roughDiel = makeMat(0.0f, 0.95f);
  auto smoothDiel = makeMat(0.0f, 0.05f);
  item.material = &roughDiel;
  auto roughPx = renderOneFrame(*rig.device, cameraBuffer, {item});
  item.material = &smoothDiel;
  auto smoothPx = renderOneFrame(*rig.device, cameraBuffer, {item});
  REQUIRE((roughPx.has_value() && smoothPx.has_value()));
  const auto cRough = readCenterPixel(*roughPx, kExtent.width, kExtent.height);
  const auto cSmooth = readCenterPixel(*smoothPx, kExtent.width, kExtent.height);
  const float ndotl = 0.3122499f;
  const float fd90Rough = 0.5f + 0.95f * (1.0f + ndotl);
  const float fd90Smooth = 0.5f + 0.05f * (1.0f + ndotl);
  const float oneMinusL5 = std::pow(1.0f - ndotl, 5.0f);
  const float smoothDiffHdr = 4.0f * ndotl * ((1.0f + (fd90Smooth - 1.0f) * oneMinusL5) / (1.03571f * kPiF));
  const float roughDiffMinHdr = 4.0f * ndotl * ((1.0f + (fd90Rough - 1.0f) * oneMinusL5) / (1.03571f * kPiF));
  INFO("oblique rough=" << int(cRough[0]) << " (minExp=" << toSrgb8(roughDiffMinHdr)
                        << ") smooth=" << int(cSmooth[0]) << " (exp=" << toSrgb8(smoothDiffHdr) << ")");
  CHECK(std::abs(int(cSmooth[0]) - toSrgb8(smoothDiffHdr)) <= 2);
  CHECK(int(cRough[0]) >= toSrgb8(roughDiffMinHdr) - 2);
  CHECK(int(cRough[0]) > int(cSmooth[0]) + 5);
}
