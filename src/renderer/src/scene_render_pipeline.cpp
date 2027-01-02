#include <atlantis/renderer/scene_render_pipeline.h>

#include <atlantis/assert.h>
#include <atlantis/log.h>
#include <atlantis/profile.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/temporal_reprojection.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <fstream>
#include <string>

namespace atlantis::renderer {
namespace {

std::optional<std::vector<std::uint32_t>> readSpirvFile(const std::filesystem::path& path) {
  std::ifstream in(path, std::ios::binary | std::ios::ate);
  if (!in) return std::nullopt;
  const auto size = in.tellg();
  if (size <= 0 || size % static_cast<std::streamoff>(sizeof(std::uint32_t)) != 0) return std::nullopt;
  in.seekg(0);
  std::vector<std::uint32_t> words(static_cast<std::size_t>(size) / sizeof(std::uint32_t));
  if (!in.read(reinterpret_cast<char*>(words.data()), size)) return std::nullopt;
  return words;
}

std::uint32_t baseSampledTextureBindingCount(const Material& material) noexcept {
  const bool ibl = material.environmentBinding() == MaterialEnvironmentBinding::Ibl;
  const bool normal = material.normalMapTexture() != nullptr;
  switch (material.pushConstantLayout()) {
    case MaterialPushConstantLayout::ObjectToWorldOnly:
      return (material.isLitTextured() || material.sampledTexture() != nullptr) ? 1U : 0U;
    case MaterialPushConstantLayout::PbrDirectLit:
      if (normal) return ibl ? 6U : 4U;
      return ibl ? 5U : 3U;
    case MaterialPushConstantLayout::PbrClearcoat:
    case MaterialPushConstantLayout::PbrSheen:
    case MaterialPushConstantLayout::PbrAnisotropic:
      if (normal) return ibl ? 5U : 4U;
      return ibl ? 4U : 3U;
    case MaterialPushConstantLayout::PbrTerrainSplat:
      return ibl ? 8U : 6U;
    case MaterialPushConstantLayout::PbrTerrainSplatArray:
      return ibl ? 9U : 7U;
  }
  ATLANTIS_CHECK_MSG(false, "unreachable MaterialPushConstantLayout");
  return 0U;
}

}  // namespace

SceneRenderPipeline::SceneRenderPipeline(rhi::Device& device, RenderPipelineShaderSet shaders) noexcept
    : device_(&device), shaders_(std::move(shaders)) {}

bool SceneRenderPipeline::isSrgbFormat(rhi::Format format) noexcept {
  return format == rhi::Format::Bgra8Srgb || format == rhi::Format::Rgba8Srgb;
}

bool SceneRenderPipeline::hasBloomPipelines() const noexcept {
  for (const auto& pipeline : bloomPipelines_) {
    if (!pipeline) return false;
  }
  return true;
}

rhi::Pipeline* SceneRenderPipeline::outputTransformPipelineFor(rhi::Format format) noexcept {
  return isSrgbFormat(format) ? outputTransformSrgbPipeline_.get() : outputTransformUnormPipeline_.get();
}

Result<SceneRenderPipeline, SceneRenderPipelineError> SceneRenderPipeline::create(
    rhi::Device& device, RenderPipelineShaderSet shaders, bool enableSky) {
  using R = Result<SceneRenderPipeline, SceneRenderPipelineError>;
  using E = SceneRenderPipelineError;

  SceneRenderPipeline pipeline(device, std::move(shaders));

  const float fullscreenTriangleVertices[6] = {
      -1.0f, -1.0f,
      3.0f,  -1.0f,
      -1.0f, 3.0f,
  };
  auto vb = device.createBuffer({.purpose = rhi::BufferPurpose::Vertex,
                                 .sizeBytes = sizeof(fullscreenTriangleVertices),
                                 .debugName = ATL_DEBUG_NAME("fullscreen_triangle_vb")});
  if (vb.isErr()) {
    ATLANTIS_LOG_ERROR("createBuffer() (fullscreen-triangle vertex) failed");
    return R::Err(E::FullscreenVertexBufferFailed);
  }
  pipeline.fullscreenTriangleVertexBuffer_ = std::move(vb.value());
  std::memcpy(pipeline.fullscreenTriangleVertexBuffer_->mappedData(), fullscreenTriangleVertices,
              sizeof(fullscreenTriangleVertices));

  const std::uint16_t fullscreenTriangleIndices[3] = {0, 1, 2};
  auto ib = device.createBuffer({.purpose = rhi::BufferPurpose::Index,
                                 .sizeBytes = sizeof(fullscreenTriangleIndices),
                                 .debugName = ATL_DEBUG_NAME("fullscreen_triangle_ib")});
  if (ib.isErr()) {
    ATLANTIS_LOG_ERROR("createBuffer() (fullscreen-triangle index) failed");
    return R::Err(E::FullscreenIndexBufferFailed);
  }
  pipeline.fullscreenTriangleIndexBuffer_ = std::move(ib.value());
  std::memcpy(pipeline.fullscreenTriangleIndexBuffer_->mappedData(), fullscreenTriangleIndices,
              sizeof(fullscreenTriangleIndices));

  auto outSampler = device.createSampler({.filter = rhi::Filter::Linear,
                                          .addressMode = rhi::AddressMode::ClampToEdge,
                                          .debugName = ATL_DEBUG_NAME("output_transform_sampler")});
  if (outSampler.isErr()) {
    ATLANTIS_LOG_ERROR("createSampler() (output-transform) failed");
    return R::Err(E::OutputTransformSamplerFailed);
  }
  pipeline.outputTransformSampler_ = std::move(outSampler.value());

  if (enableSky) {
    auto sky = device.createPipeline({
        .vertexShader = {pipeline.shaders_.sky.vertexSpirv.data(), pipeline.shaders_.sky.vertexSpirv.size()},
        .fragmentShader = {pipeline.shaders_.sky.fragmentSpirv.data(), pipeline.shaders_.sky.fragmentSpirv.size()},
        .vertexInputLayout = pipeline.shaders_.sky.layout,
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .depthFormat = rhi::DepthFormat::D32Sfloat,
        .sampledTextureBindingCount = 1,
        .hasDepthAttachment = true,
        .depthWriteEnabled = false,
        .debugName = ATL_DEBUG_NAME("pipeline:sky"),
    });
    if (sky.isErr()) {
      ATLANTIS_LOG_ERROR("createPipeline() (sky) failed");
      return R::Err(E::SkyPipelineFailed);
    }
    pipeline.skyPipeline_ = std::move(sky.value());
  }

  auto shadowMap = device.createShadowMap(
      {.extent = {.width = 1024, .height = 1024}, .debugName = ATL_DEBUG_NAME("shadow_map")});
  if (shadowMap.isErr()) {
    ATLANTIS_LOG_ERROR("createShadowMap() failed");
    return R::Err(E::ShadowMapFailed);
  }
  pipeline.shadowMap_ = std::move(shadowMap.value());

  auto shadowSampler = device.createSampler({.filter = rhi::Filter::Nearest,
                                             .addressMode = rhi::AddressMode::ClampToEdge,
                                             .debugName = ATL_DEBUG_NAME("shadow_map_sampler")});
  if (shadowSampler.isErr()) {
    ATLANTIS_LOG_ERROR("createSampler() (shadow map) failed");
    return R::Err(E::ShadowSamplerFailed);
  }
  pipeline.shadowMapSampler_ = std::move(shadowSampler.value());

  auto shadowCast = device.createPipeline({
      .vertexShader = {pipeline.shaders_.shadowCast.vertexSpirv.data(),
                       pipeline.shaders_.shadowCast.vertexSpirv.size()},
      .fragmentShader = {pipeline.shaders_.shadowCast.fragmentSpirv.data(),
                         pipeline.shaders_.shadowCast.fragmentSpirv.size()},
      .vertexInputLayout = pipeline.shaders_.shadowCast.layout,
      .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = sizeof(float) * 16,
      .sampledTextureBindingCount = 0,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = true,
      .depthWriteEnabled = true,
      .hasColorAttachment = false,
      .debugName = ATL_DEBUG_NAME("pipeline:shadow_cast"),
  });
  if (shadowCast.isErr()) {
    ATLANTIS_LOG_ERROR("createPipeline() (shadow-cast) failed");
    return R::Err(E::ShadowCastPipelineFailed);
  }
  pipeline.shadowCastPipeline_ = std::move(shadowCast.value());

  if (pipeline.shaders_.bloomDownsample && pipeline.shaders_.bloomUpsample && pipeline.shaders_.bloomComposite) {
    auto bloom = pipeline.createBloomPipelinesFromBlobs(
        *pipeline.shaders_.bloomDownsample, *pipeline.shaders_.bloomUpsample, *pipeline.shaders_.bloomComposite);
    if (!bloom) return R::Err(E::BloomPipelineFailed);
    pipeline.bloomPipelines_ = std::move(*bloom);
  }

  auto lightSpace = device.createBuffer(
      {.purpose = rhi::BufferPurpose::Uniform, .sizeBytes = 128, .debugName = ATL_DEBUG_NAME("shadow_light_space_uniform")});
  if (lightSpace.isErr()) {
    ATLANTIS_LOG_ERROR("createBuffer() (shadow light-space uniform) failed");
    return R::Err(E::ShadowLightSpaceBufferFailed);
  }
  pipeline.shadowLightSpaceBuffer_ = std::move(lightSpace.value());

  return R::Ok(std::move(pipeline));
}

std::optional<SceneRenderPipeline::BloomPipelineArray> SceneRenderPipeline::createBloomPipelinesFromBlobs(
    const ShaderPairBlob& downsample, const ShaderPairBlob& upsample, const ShaderPairBlob& composite,
    bool isolated) {
  BloomPipelineArray pipelines;
  for (std::size_t i = 0; i < kBloomPipelineCount; ++i) {
    const auto pair = bloomPipelineShaderPair(i);
    const ShaderPairBlob& blob = pair == BloomShaderPair::Downsample
                                     ? downsample
                                     : (pair == BloomShaderPair::Upsample ? upsample : composite);
    auto result = device_->createPipeline({
        .vertexShader = {blob.vertexSpirv.data(), blob.vertexSpirv.size()},
        .fragmentShader = {blob.fragmentSpirv.data(), blob.fragmentSpirv.size()},
        .vertexInputLayout = blob.layout,
        .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = 16,
        .sampledTextureBindingCount = bloomPipelineSamplerCount(i),
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = false,
        .isolatedBindingsOnly = isolated,
        .debugName = ATL_DEBUG_NAME(isolated ? "look_capture_bloom" : ("pipeline:bloom_" + std::to_string(i))),
    });
    if (result.isErr()) {
      ATLANTIS_LOG_ERROR("createPipeline() (bloom, instance {}) failed", i);
      return std::nullopt;
    }
    pipelines[i] = std::move(result.value());
  }
  return pipelines;
}

rhi::Pipeline* SceneRenderPipeline::ensureProceduralSkyPipeline() {
  if (proceduralSkyPipeline_ || proceduralSkyAttempted_) return proceduralSkyPipeline_.get();
  proceduralSkyAttempted_ = true;
  const auto* artifact = shaders_.findArtifact("sky/procedural_sky");
  if (!artifact) return nullptr;
  const auto fragment = readSpirvFile(artifact->fragmentSpirv);
  if (!fragment) return nullptr;
  std::vector<std::uint32_t> vertexStorage;
  std::span<const std::uint32_t> vertexSpan = shaders_.sky.vertexSpirv;
  if (vertexSpan.empty()) {
    auto loadedVert = readSpirvFile(artifact->vertexSpirv);
    if (!loadedVert) return nullptr;
    vertexStorage = std::move(*loadedVert);
    vertexSpan = vertexStorage;
  }
  const rhi::VertexInputLayout layout =
      shaders_.sky.layout.strideBytes != 0U
          ? shaders_.sky.layout
          : rhi::VertexInputLayout{sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}};
  auto created = device_->createPipeline({
      .vertexShader = {vertexSpan.data(), vertexSpan.size()},
      .fragmentShader = {fragment->data(), fragment->size()},
      .vertexInputLayout = layout,
      .colorFormat = rhi::HdrFormat::Rgba16Float,
      .depthFormat = rhi::DepthFormat::D32Sfloat,
      .sampledTextureBindingCount = 0,
      .hasCameraUniformBinding = true,
      .hasDepthAttachment = true,
      .depthWriteEnabled = false,
      .debugName = ATL_DEBUG_NAME("pipeline:procedural_sky"),
  });
  if (created.isOk()) {
    proceduralSkyPipeline_ = std::move(created.value());
  } else {
    ATLANTIS_LOG_WARN("Failed to create procedural sky pipeline; falling back to legacy sky");
  }
  return proceduralSkyPipeline_.get();
}

std::unique_ptr<rhi::Pipeline> SceneRenderPipeline::createOutputTransformPipeline(rhi::Format format) {
  const bool useSrgb = isSrgbFormat(format);
  const ShaderPairBlob& pair = useSrgb ? shaders_.outputTransformSrgb : shaders_.outputTransformUnorm;
  auto result = device_->createPipeline({
      .vertexShader = {pair.vertexSpirv.data(), pair.vertexSpirv.size()},
      .fragmentShader = {pair.fragmentSpirv.data(), pair.fragmentSpirv.size()},
      .vertexInputLayout = pair.layout,
      .colorFormat = format,
      .pushConstantSizeBytes = 32U,
      .sampledTextureBindingCount = 1,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = false,
      .debugName = ATL_DEBUG_NAME("pipeline:output_transform"),
  });
  return result.isOk() ? std::move(result.value()) : nullptr;
}

void SceneRenderPipeline::commitOutputTransformPipeline(rhi::Format format, std::unique_ptr<rhi::Pipeline> pipeline) {
  if (isSrgbFormat(format)) {
    outputTransformSrgbPipeline_ = std::move(pipeline);
  } else {
    outputTransformUnormPipeline_ = std::move(pipeline);
  }
}

rhi::Pipeline* SceneRenderPipeline::prepareLensOutputPipeline(rhi::Format format) {
  auto [entry, inserted] = outputTransformLensPipelines_.try_emplace(format);
  if (inserted) {
    const bool srgb = isSrgbFormat(format);
    const ShaderPairBlob& pair = srgb ? shaders_.outputTransformSrgb : shaders_.outputTransformUnorm;
    const std::array<rhi::SpecializationConstant, 2> spec = {
        rhi::SpecializationConstant{.constantId = 0, .value = srgb ? 0U : 1U},
        rhi::SpecializationConstant{.constantId = 2, .value = 1U},
    };
    auto pipeline = device_->createPipeline({
        .vertexShader = {pair.vertexSpirv.data(), pair.vertexSpirv.size()},
        .fragmentShader = {pair.fragmentSpirv.data(), pair.fragmentSpirv.size()},
        .vertexInputLayout = pair.layout,
        .colorFormat = format,
        .pushConstantSizeBytes = 32U,
        .sampledTextureBindingCount = 1,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = false,
        .fragmentSpecializationConstants = spec,
        .debugName = ATL_DEBUG_NAME("pipeline:output_transform:lens"),
    });
    if (pipeline.isOk()) entry->second = std::move(pipeline.value());
  }
  return entry->second.get();
}

std::optional<FilmicOutput> SceneRenderPipeline::prepareFilmicOutput(
    rhi::Format format, const ViewColorGradingSettings& grading, bool shadowGradeActive, bool lookLutActive,
    bool lensActive) {
  const std::uint32_t op = static_cast<std::uint32_t>(grading.toneMapOperator);
  const auto key = std::tuple{format, op, shadowGradeActive, lookLutActive, lensActive};
  auto [entry, inserted] = filmicOutputPipelines_.try_emplace(key);
  if (inserted) {
    const bool srgb = isSrgbFormat(format);
    const auto* artifact = shaders_.findArtifact("output_transform_filmic");
    std::optional<std::vector<std::uint32_t>> fragment;
    if (artifact) {
      fragment = readSpirvFile(artifact->fragmentSpirv);
    } else if (!shaders_.shadowGradeUnormFragmentSpirvPath.empty()) {
      const auto fallbackPath =
          std::filesystem::path(shaders_.shadowGradeUnormFragmentSpirvPath).parent_path() /
          "output_transform_filmic.frag.spv";
      fragment = readSpirvFile(fallbackPath);
    }
    if (fragment) {
      const ShaderPairBlob& outPair = srgb ? shaders_.outputTransformSrgb : shaders_.outputTransformUnorm;
      const std::array<rhi::SpecializationConstant, 5> spec = {
          rhi::SpecializationConstant{.constantId = 0, .value = srgb ? 0U : 1U},
          rhi::SpecializationConstant{.constantId = 1, .value = shadowGradeActive ? 1U : 0U},
          rhi::SpecializationConstant{.constantId = 2, .value = lensActive ? 1U : 0U},
          rhi::SpecializationConstant{.constantId = 3, .value = op},
          rhi::SpecializationConstant{.constantId = 4, .value = lookLutActive ? 1U : 0U},
      };
      auto pipeline = device_->createPipeline({
          .vertexShader = {outPair.vertexSpirv.data(), outPair.vertexSpirv.size()},
          .fragmentShader = {fragment->data(), fragment->size()},
          .vertexInputLayout = outPair.layout,
          .colorFormat = format,
          .pushConstantSizeBytes = 112U,
          .sampledTextureBindingCount = 2,
          .hasCameraUniformBinding = false,
          .hasDepthAttachment = false,
          .fragmentSpecializationConstants = spec,
          .debugName = ATL_DEBUG_NAME("pipeline:output_transform:filmic"),
      });
      if (pipeline.isOk()) {
        entry->second = std::move(pipeline.value());
      } else {
        ATLANTIS_LOG_ERROR("Failed to create filmic output-transform pipeline");
      }
    }
  }
  if (!entry->second) return std::nullopt;
  return FilmicOutput{
      .pipeline = *entry->second,
      .exposureBiasEv = grading.exposureBiasEv,
      .contrast = grading.contrast,
      .saturation = grading.saturation,
      .temperature = grading.temperature,
      .tint = grading.tint,
      .agxPunchy = grading.agxPunchy,
      .liftRgb = grading.liftRgb,
      .gammaRgb = grading.gammaRgb,
      .gainRgb = grading.gainRgb,
  };
}

std::optional<VolumetricFogRenderInput> SceneRenderPipeline::prepareCaptureVolumetricFog(
    VolumetricFogResources& resources, rhi::Extent2D extent, const ViewVolumetricFogSettings& settings,
    const ViewCameraState& camera, bool hasShadowMap, bool hasLocalShadow, bool hasWorldProbe,
    bool blackSkyBackground, bool isolated) {
  if (!settings.active()) return std::nullopt;
  if (!resources.prepare(*device_, shaders_, extent, isolated)) return std::nullopt;
  return resources.prepareFrame(settings, camera, extent, hasShadowMap, hasLocalShadow, hasWorldProbe,
                                blackSkyBackground, /*sceneGeneration=*/0U, /*cameraIdentity=*/0U,
                                /*allowTemporal=*/false);
}

std::optional<ShadowGradeOutput> SceneRenderPipeline::prepareShadowGradeOutput(
    rhi::Format format, const ViewShadowGradeSettings& grade, bool lensActive) {
  const auto key = std::pair{format, lensActive};
  auto existing = shadowGradePipelines_.find(key);
  if (existing == shadowGradePipelines_.end()) {
    const bool srgb = isSrgbFormat(format);
    const auto* artifact = shaders_.findArtifact("output_transform_shadow_grade");
    const std::filesystem::path fragmentPath =
        artifact ? artifact->fragmentSpirv
                 : std::filesystem::path(srgb ? shaders_.shadowGradeSrgbFragmentSpirvPath
                                              : shaders_.shadowGradeUnormFragmentSpirvPath);
    const auto fragment = readSpirvFile(fragmentPath);
    if (!fragment) {
      ATLANTIS_LOG_ERROR("Failed to load camera shadow grade shader {}", fragmentPath.string());
      return std::nullopt;
    }
    const ShaderPairBlob& outPair = srgb ? shaders_.outputTransformSrgb : shaders_.outputTransformUnorm;
    const std::array<rhi::SpecializationConstant, 2> spec = {
        rhi::SpecializationConstant{.constantId = 0, .value = srgb ? 0U : 1U},
        rhi::SpecializationConstant{.constantId = 2, .value = lensActive ? 1U : 0U},
    };
    auto pipeline = device_->createPipeline({
        .vertexShader = {outPair.vertexSpirv.data(), outPair.vertexSpirv.size()},
        .fragmentShader = {fragment->data(), fragment->size()},
        .vertexInputLayout = outPair.layout,
        .colorFormat = format,
        .pushConstantSizeBytes = 44U,
        .sampledTextureBindingCount = 1,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = false,
        .fragmentSpecializationConstants = spec,
        .debugName = ATL_DEBUG_NAME(lensActive ? "pipeline:output_transform:shadow_grade:lens"
                                               : "pipeline:output_transform:shadow_grade"),
    });
    if (pipeline.isErr()) {
      ATLANTIS_LOG_ERROR("Failed to create camera shadow grade output pipeline");
      return std::nullopt;
    }
    existing = shadowGradePipelines_.try_emplace(key, std::move(pipeline.value())).first;
  }
  return ShadowGradeOutput{existing->second.get(), grade.strength, grade.lower, grade.upper};
}

std::optional<LookLutOutput> SceneRenderPipeline::prepareLookLutOutput(
    rhi::Format format, const rhi::SampledTexture& texture, float strength, bool shadowGradeActive, bool lensActive) {
  const auto key = std::tuple{format, shadowGradeActive, lensActive};
  auto [entry, inserted] = lookLutPipelines_.try_emplace(key);
  if (inserted) {
    const bool srgb = isSrgbFormat(format);
    const auto* artifact = shaders_.findArtifact("output_transform_look_lut");
    const std::string shaderName =
        std::string(shadowGradeActive ? "shadow_look_lut_" : "look_lut_") + (lensActive ? "lens_" : "") +
        (srgb ? "srgb" : "unorm");
    std::optional<std::vector<std::uint32_t>> fragment;
    if (artifact) {
      fragment = readSpirvFile(artifact->fragmentSpirv);
    } else if (!shaders_.shadowGradeUnormFragmentSpirvPath.empty()) {
      const auto fallbackPath =
          std::filesystem::path(shaders_.shadowGradeUnormFragmentSpirvPath).parent_path() /
          "output_transform_look_lut.frag.spv";
      fragment = readSpirvFile(fallbackPath);
    }
    if (fragment) {
      const ShaderPairBlob& outPair = srgb ? shaders_.outputTransformSrgb : shaders_.outputTransformUnorm;
      const std::array<rhi::SpecializationConstant, 3> spec = {
          rhi::SpecializationConstant{.constantId = 0, .value = srgb ? 0U : 1U},
          rhi::SpecializationConstant{.constantId = 1, .value = shadowGradeActive ? 1U : 0U},
          rhi::SpecializationConstant{.constantId = 2, .value = lensActive ? 1U : 0U},
      };
      auto pipeline = device_->createPipeline({
          .vertexShader = {outPair.vertexSpirv.data(), outPair.vertexSpirv.size()},
          .fragmentShader = {fragment->data(), fragment->size()},
          .vertexInputLayout = outPair.layout,
          .colorFormat = format,
          .pushConstantSizeBytes = 48U,
          .sampledTextureBindingCount = 2,
          .hasCameraUniformBinding = false,
          .hasDepthAttachment = false,
          .fragmentSpecializationConstants = spec,
          .debugName = ATL_DEBUG_NAME("pipeline:output_transform:" + shaderName),
      });
      if (pipeline.isOk()) entry->second = std::move(pipeline.value());
    }
    if (!entry->second) {
      ATLANTIS_LOG_WARN("Camera look LUT pipeline {} unavailable; using the legacy output transform", shaderName);
    }
  }
  if (!entry->second) return std::nullopt;
  return LookLutOutput{*entry->second, const_cast<rhi::SampledTexture&>(texture), strength};
}

std::unique_ptr<rhi::Pipeline> SceneRenderPipeline::createFullscreenHdrPipeline(
    std::string_view shaderId, [[maybe_unused]] std::string_view name, std::uint32_t textureCount,
    std::uint32_t pushBytes, bool depthAttachment, std::span<const rhi::SpecializationConstant> fragmentSpecConstants) {
  const auto* artifact = shaders_.findArtifact(shaderId);
  if (!artifact) return {};
  const auto vertex = readSpirvFile(artifact->vertexSpirv);
  const auto fragment = readSpirvFile(artifact->fragmentSpirv);
  if (!vertex || !fragment) return {};
  auto result = device_->createPipeline({
      .vertexShader = {vertex->data(), vertex->size()},
      .fragmentShader = {fragment->data(), fragment->size()},
      .vertexInputLayout = {sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}},
      .colorFormat = rhi::HdrFormat::Rgba16Float,
      .pushConstantSizeBytes = pushBytes,
      .sampledTextureBindingCount = textureCount,
      .hasCameraUniformBinding = false,
      .hasDepthAttachment = depthAttachment,
      .depthWriteEnabled = false,
      .depthTestEnabled = false,
      .fragmentSpecializationConstants = fragmentSpecConstants,
      .debugName = ATL_DEBUG_NAME(name),
  });
  return result.isOk() ? std::move(result.value()) : nullptr;
}

std::unique_ptr<rhi::Pipeline> SceneRenderPipeline::buildMaterialVariantPipeline(
    const Material& material, const MaterialVariantRequest& request, std::uint32_t& outBinding) {
  using Layout = MaterialPushConstantLayout;
  using Words = std::vector<std::uint32_t>;
  const bool ibl = material.environmentBinding() == MaterialEnvironmentBinding::Ibl;
  const bool normal = material.normalMapTexture() != nullptr;
  const bool packed = material.metallicRoughnessMap() != nullptr;
  const bool occlusion = material.occlusionMap() != nullptr;

  const Words* vertex = &shaders_.minimalMesh.vertexSpirv;
  const Words* fragment = &shaders_.minimalMesh.fragmentSpirv;
  const rhi::VertexInputLayout* layout = &shaders_.minimalMesh.layout;
  std::uint32_t push = 64;
  std::uint32_t count = 0;

  const auto select = [&](const ShaderPairBlob& pair, const Words& fs, std::uint32_t size) {
    vertex = &pair.vertexSpirv;
    fragment = &fs;
    layout = &pair.layout;
    push = size;
    count = baseSampledTextureBindingCount(material) + (packed ? 1U : 0U) + (occlusion ? 1U : 0U);
  };

  switch (material.pushConstantLayout()) {
    case Layout::ObjectToWorldOnly:
      if (material.isLitTextured()) {
        select(shaders_.litTextured, shaders_.litTextured.fragmentSpirv, 64);
      } else if (material.sampledTexture()) {
        select(shaders_.unlitTextured, shaders_.unlitTextured.fragmentSpirv, 64);
      }
      break;
    case Layout::PbrDirectLit:
      if (ibl && normal) {
        select(shaders_.pbrIblNormalMap,
               occlusion ? (packed ? shaders_.occlusionNormalPackedFragmentSpirv : shaders_.occlusionNormalFragmentSpirv)
                         : shaders_.pbrIblNormalMap.fragmentSpirv,
               128);
      } else if (ibl) {
        select(shaders_.pbrIbl,
               occlusion ? (packed ? shaders_.occlusionPackedFragmentSpirv : shaders_.occlusionFragmentSpirv)
                         : shaders_.pbrIbl.fragmentSpirv,
               128);
      } else if (normal) {
        select(shaders_.pbrDirectLitNormalMap,
               packed ? shaders_.packedNormalFragmentSpirv : shaders_.pbrDirectLitNormalMap.fragmentSpirv, 128);
      } else {
        select(shaders_.pbrDirectLit,
               packed ? shaders_.packedFragmentSpirv : shaders_.pbrDirectLit.fragmentSpirv, 128);
      }
      break;
    case Layout::PbrClearcoat:
      if (normal) {
        select(shaders_.pbrClearcoatIblNormalMap, shaders_.pbrClearcoatIblNormalMap.fragmentSpirv, 112);
      } else {
        select(shaders_.pbrClearcoatIbl, shaders_.pbrClearcoatIbl.fragmentSpirv, 112);
      }
      break;
    case Layout::PbrSheen:
      if (normal) {
        select(shaders_.pbrSheenIblNormalMap, shaders_.pbrSheenIblNormalMap.fragmentSpirv, 128);
      } else {
        select(shaders_.pbrSheenIbl, shaders_.pbrSheenIbl.fragmentSpirv, 128);
      }
      break;
    case Layout::PbrAnisotropic:
      if (normal) {
        select(shaders_.pbrAnisotropicIblNormalMap, shaders_.pbrAnisotropicIblNormalMap.fragmentSpirv, 112);
      } else {
        select(shaders_.pbrAnisotropicIbl, shaders_.pbrAnisotropicIbl.fragmentSpirv, 112);
      }
      break;
    case Layout::PbrTerrainSplat:
      if (ibl) {
        select(shaders_.pbrTerrainSplatIbl, shaders_.pbrTerrainSplatIbl.fragmentSpirv, 128);
      } else {
        select(shaders_.pbrTerrainSplatDirectLit, shaders_.pbrTerrainSplatDirectLit.fragmentSpirv, 128);
      }
      break;
    case Layout::PbrTerrainSplatArray:
      if (ibl) {
        select(shaders_.pbrTerrainSplatArrayIbl, shaders_.pbrTerrainSplatArrayIbl.fragmentSpirv, 128);
      } else {
        select(shaders_.pbrTerrainSplatArrayDirectLit, shaders_.pbrTerrainSplatArrayDirectLit.fragmentSpirv, 128);
      }
      break;
  }

  std::optional<Words> receiverVertex;
  std::optional<Words> receiverFragment;
  std::vector<rhi::SpecializationConstant> fragmentSpecConstants;
  if (request.planarReceiver || request.diffuseGi || request.transparentProbeGi) {
    if ((request.planarReceiver || request.transparentProbeGi) &&
        material.pushConstantLayout() != Layout::PbrDirectLit) {
      return {};
    }
    std::string shader;
    switch (material.pushConstantLayout()) {
      case Layout::ObjectToWorldOnly:
        if (material.isLitTextured()) {
          shader = "lit_textured";
        } else {
          shader = material.sampledTexture() ? "textured_quad" : "minimal_mesh";
        }
        break;
      case Layout::PbrDirectLit:
        shader = ibl ? "pbr_ibl" : "pbr_direct_lit";
        break;
      case Layout::PbrClearcoat:
        shader = "pbr_clearcoat_ibl";
        break;
      case Layout::PbrSheen:
        shader = "pbr_sheen_ibl";
        break;
      case Layout::PbrAnisotropic:
        shader = "pbr_anisotropic_ibl";
        break;
      case Layout::PbrTerrainSplat:
      case Layout::PbrTerrainSplatArray:
        return {};
    }
    if (normal) shader += "_normal_map";
    if (ibl && occlusion) {
      shader += packed ? "_occlusion_packed" : "_occlusion";
    } else if (packed) {
      shader += "_metallic_roughness";
    }
    std::string logicalId;
    if (request.transparentProbeGi) {
      if (request.transparentProbeGi->omitSpecular && ibl) {
        fragmentSpecConstants.push_back(rhi::SpecializationConstant{.constantId = 0, .value = 1U});
      }
      logicalId = "deferred/probe_gi/";
      if (request.transparentProbeGi->localShadow) {
        logicalId += "local_shadow/";
        ++count;
      }
      logicalId += shader;
    } else if (request.diffuseGi) {
      if (request.diffuseGi->omitSpecular && ibl && material.pushConstantLayout() == Layout::PbrDirectLit) {
        fragmentSpecConstants.push_back(rhi::SpecializationConstant{.constantId = 0, .value = 1U});
      }
      logicalId = "ssgi/";
      if (request.diffuseGi->ambientOcclusion) {
        logicalId += "ao/";
        ++count;
      }
      if (request.diffuseGi->localShadow) {
        logicalId += "local_shadow/";
        ++count;
      }
      logicalId += shader;
    } else {
      logicalId = "planar/" + shader;
    }
    const auto* artifact = shaders_.findArtifact(logicalId);
    if (!artifact) {
      if (request.diffuseGi) ATLANTIS_LOG_WARN("Screen-space diffuse GI shader missing: {}", logicalId);
      return {};
    }
    receiverVertex = readSpirvFile(artifact->vertexSpirv);
    receiverFragment = readSpirvFile(artifact->fragmentSpirv);
    if (!receiverVertex || !receiverFragment) {
      if (request.diffuseGi) ATLANTIS_LOG_WARN("Screen-space diffuse GI shader unreadable: {}", logicalId);
      return {};
    }
    vertex = &*receiverVertex;
    fragment = &*receiverFragment;
    if (request.planarReceiver) outBinding = ++count;
  }

  if (request.deferred) {
    if (material.pushConstantLayout() == Layout::PbrDirectLit) {
      count = 2U + (normal ? 1U : 0U) + (packed ? 1U : 0U) + (occlusion ? 1U : 0U);
    } else if (material.pushConstantLayout() == Layout::PbrTerrainSplat) {
      count = 5U;
    } else if (material.pushConstantLayout() == Layout::PbrTerrainSplatArray) {
      count = 6U;
    }
    if (material.pushConstantLayout() == Layout::ObjectToWorldOnly && material.isLitTextured() &&
        request.deferredPointReceiver) {
      ++count;
    }
    if (request.preparedDeferredFragment) {
      fragment = request.preparedDeferredFragment;
    } else {
      const auto logicalId = deferredMaterialShader(material, request.deferredPointReceiver);
      const auto* artifact = shaders_.findArtifact(logicalId);
      if (!artifact) return {};
      receiverFragment = readSpirvFile(artifact->fragmentSpirv);
      if (!receiverFragment) return {};
      fragment = &*receiverFragment;
    }
  }

  if (vertex->empty() || fragment->empty()) return {};
  const bool transparentBlend =
      (request.planarReceiver || request.transparentProbeGi.has_value()) &&
      material.alphaMode() == MaterialAlphaMode::Blend;
  if (transparentBlend) {
    fragmentSpecConstants.push_back(rhi::SpecializationConstant{.constantId = 1, .value = 1U});
  }
  auto pipeline = device_->createPipeline({
      .vertexShader = {vertex->data(), vertex->size()},
      .fragmentShader = {fragment->data(), fragment->size()},
      .vertexInputLayout = *layout,
      .colorFormat = rhi::HdrFormat::Rgba16Float,
      .depthFormat = rhi::DepthFormat::D32Sfloat,
      .pushConstantSizeBytes = push,
      .sampledTextureBindingCount = count,
      .depthWriteEnabled = !(request.planarReceiver || transparentBlend),
      .colorBlendMode = transparentBlend
                            ? rhi::ColorBlendMode::PremultipliedAlpha
                            : (request.planarReceiver ? rhi::ColorBlendMode::AlphaBlend : rhi::ColorBlendMode::Disabled),
      .cullMode = transparentBlend ? rhi::CullMode::Back : rhi::CullMode::None,
      .isolatedBindingsOnly = request.isolated,
      .hasDiffuseGiAttachments = request.diffuseGi.has_value(),
      .colorAttachmentLayout =
          request.deferred ? rhi::ColorAttachmentLayout::ThreeHdr : rhi::ColorAttachmentLayout::Default,
      .fragmentSpecializationConstants = fragmentSpecConstants,
      .fragmentStorageBufferCount = request.transparentProbeGi ? 2U : 0U,
      .debugName = ATL_DEBUG_NAME(request.transparentProbeGi
                                      ? "pipeline:transparent_probe_gi"
                                      : (request.diffuseGi
                                             ? "pipeline:ssgi_material"
                                             : (request.planarReceiver ? "pipeline:planar_receiver"
                                                                       : "pipeline:planar_producer"))),
  });
  if (request.diffuseGi && pipeline.isErr()) {
    ATLANTIS_LOG_WARN("Screen-space diffuse GI material pipeline creation failed ({})",
                      static_cast<int>(pipeline.error()));
  }
  return pipeline.isOk() ? std::move(pipeline.value()) : nullptr;
}

void SceneRenderPipeline::ensureLiveAttachments(SceneRenderView& view, rhi::Extent2D extent, bool wantsBloom,
                                                std::optional<RenderPath> renderPathRequest, bool enableDeferredPath) {
  if (view.lastSeenExtent.has_value() && extent == *view.lastSeenExtent) return;

  rhi::AllocationLimit ordinaryDepthLimit{UINT64_MAX};
  std::uint64_t retiringGiBytes = 0;
  std::uint64_t retiringDeferredBytes = 0;
  std::uint64_t beforeResizeBytes = 0;
  std::uint64_t retainedResizeBytes = 0;
  if (enableDeferredPath) {
    const auto retiringPlanarBytes = view.planarResources.allocationBytes();
    if (renderPathRequest == RenderPath::Deferred && retiringPlanarBytes) {
      ATLANTIS_LOG_INFO("Planar resize retired_bytes={}", retiringPlanarBytes);
      view.planarResources = {};
    }
    retiringGiBytes = view.deferredLive.gi.bytes;
    retiringDeferredBytes = (view.deferredLive.resolve ? view.depthOfField.colorBytes : 0) + retiringGiBytes;
    if (view.diffuseGi.imageBytes) {
      view.diffuseGi = {};
      view.diffuseGiDraws.clear();
    }
    if (retiringDeferredBytes) {
      beforeResizeBytes = view.deferredLiveBytes + std::min(view.ordinaryDepthBytes, view.deferredLive.depthBytes);
      // Presentation acquisition settled work using the old effect targets.
      view.deferredLiveBytes -= retiringDeferredBytes;
      retainedResizeBytes = beforeResizeBytes - retiringDeferredBytes;
      view.depthOfField = {};
      view.deferredLive.gi = {};
      view.deferredKey.reset();
      ordinaryDepthLimit.maxBytes = kDeferredPeakBudget - retainedResizeBytes;
    }
  }

  auto newTextureResult = device_->createTexture({
      .extent = extent,
      .format = rhi::DepthFormat::D32Sfloat,
      .debugName = ATL_DEBUG_NAME("depth"),
      .allocation = (enableDeferredPath && renderPathRequest == RenderPath::Deferred) ? &ordinaryDepthLimit : nullptr,
  });
  if (enableDeferredPath && retiringDeferredBytes) {
    const auto peak = std::max(beforeResizeBytes, retainedResizeBytes + ordinaryDepthLimit.committedBytes);
    ATLANTIS_LOG_INFO("Deferred {} resize peak_bytes={} retained_bytes={} new_depth_bytes={}",
                      retiringGiBytes ? "SSGI" : "DoF", peak, retainedResizeBytes, ordinaryDepthLimit.committedBytes);
  }

  auto newHdrColorTargetResult =
      device_->createHdrColorTarget({.extent = extent, .debugName = ATL_DEBUG_NAME("hdr_color")});
  std::optional<Result<BloomTargets, CreateBloomTargetsError>> newBloomTargetsResult;
  if (wantsBloom) newBloomTargetsResult.emplace(createBloomTargets(*device_, extent, nullptr, false));
  const bool bloomTargetsFailed = newBloomTargetsResult.has_value() && newBloomTargetsResult->isErr();
  if (newTextureResult.isErr() || newHdrColorTargetResult.isErr() || bloomTargetsFailed) {
    if (bloomTargetsFailed) {
      ATLANTIS_LOG_ERROR(
          "createBloomTargets() failed during resize -- keeping the existing bloom targets and retrying next frame");
    }
    if (newTextureResult.isErr()) {
      ATLANTIS_LOG_ERROR(
          "createTexture() (depth) failed during resize -- keeping the existing depth Texture and retrying next frame");
    }
    if (newHdrColorTargetResult.isErr()) {
      ATLANTIS_LOG_ERROR(
          "createHdrColorTarget() failed during resize -- keeping the existing HdrColorTarget and retrying next frame");
    }
  } else {
    view.depthTexture = std::move(newTextureResult.value());
    if (enableDeferredPath) {
      view.ordinaryDepthBytes = ordinaryDepthLimit.committedBytes;
      view.deferredFallbackDepthBytes = 0;
    }
    view.hdrColorTarget = std::move(newHdrColorTargetResult.value());
    view.transientHdrExtra.reset();
    if (newBloomTargetsResult.has_value()) {
      view.bloomTargets.reset();
      view.bloomTargets.emplace(std::move(newBloomTargetsResult->value()));
    }
    view.lastSeenExtent = extent;
  }
}

PreparedLiveView SceneRenderPipeline::prepareLiveView(SceneRenderView& view, const LiveViewPrepareInput& input) {
  PreparedLiveView out{};
  out.beautyCamera = input.camera;
  out.unjitteredCamera = input.camera;
  out.sceneGeneration = input.sceneGeneration;
  out.cameraIdentity = input.cameraIdentity;
  out.temporalSource = input.temporalSource;
  out.temporalContentDigest = input.temporalContentDigest;

  if (input.localShadowLight && !view.localShadowUnavailable) {
    if (!view.localShadowAtlas) view.localShadowAtlas = createLocalShadowAtlas("point-shadow-atlas");
    if (view.localShadowAtlas && prepareLocalShadowPipelines(view, input.drawItems, *input.localShadowLight)) {
      if (const auto ls = localShadowInput(*input.localShadowLight, view.localShadowAtlas.get(), input.drawItems)) {
        out.localShadow.emplace(*ls);
        out.localShadowActive = true;
      }
    } else {
      view.localShadowUnavailable = true;
      logLocalShadowFallback(view, input.sceneGeneration);
    }
  }

  bool deferredFrame = false;
  if (input.enableDeferredPath) {
    if (input.renderPathRequest == RenderPath::Deferred) {
      const unsigned lighting = (input.hasEnvironment ? 1U : 0U) | (out.localShadow ? 2U : 0U);
      deferredFrame = prepareDeferredLive(view, input.effects, input.extent, input.drawItems, lighting,
                                          input.materialsAddedThisFrame,
                                          input.localShadowLight.has_value() && !out.localShadow, input.camera,
                                          input.sceneGeneration, out.fatalMaterialRestoreFailure,
                                          input.diffuseGiSurfaceCache, input.hasVfxParticles);
      if (out.fatalMaterialRestoreFailure) return out;
    } else if (!view.deferredForwardReported) {
      reportRenderPath("live", input.extent, RenderPath::Forward, false,
                       input.renderPathRequest.has_value() ? "explicit-forward" : "default-forward", 0);
      view.deferredForwardReported = true;
    }
  }
  out.deferredActive = deferredFrame;

  const bool hasForwardSurfaceCache =
      input.diffuseGiSurfaceCache != nullptr && !input.diffuseGiSurfaceCache->bomWords.empty();
  const bool falseColorGiDebug = giDebugViewUsesFalseColorBypass(
      input.effects.giDebugView, input.enableDeferredPath && deferredFrame, input.effects.diffuseGiMode,
      input.effects.specularGiMode, hasForwardSurfaceCache);
  out.falseColorGiDebug = falseColorGiDebug;
  const float temporalExposure = falseColorGiDebug ? 1.0f : std::exp2(input.effects.exposureCompensationEv);

  const std::uint64_t baseTemporalDigest = (input.localShadowLight && !out.localShadowActive)
                                               ? input.temporalContentDigestFallback
                                               : input.temporalContentDigest;
  // Cut TAA history cleanly when toggling GiDebugView so false-color and beauty frames never ghost into each other.
  out.temporalContentDigest =
      (input.effects.giDebugView == GiDebugView::Off)
          ? baseTemporalDigest
          : (baseTemporalDigest ^ (static_cast<std::uint64_t>(input.effects.giDebugView) * 0x9E3779B97F4A7C15ULL));

  const bool wantsDof = input.effects.depthOfField.active;
  if (input.effects.temporalAntialiasing) {
    bool ready = false;
    view.deferredBlendGiDraws.clear();
  if (input.enableDeferredPath && deferredFrame) {
      ready = true;
    } else {
      const bool blend =
          input.hasVfxParticles || std::ranges::any_of(input.drawItems, [](const auto& item) {
            return isTransparentAlphaMode(item.material->alphaMode());
          });
      rhi::AllocationLimit* limit = nullptr;
      rhi::AllocationLimit fallbackBudget{};
      if (input.enableDeferredPath && input.renderPathRequest == RenderPath::Deferred) {
        const auto retained = view.temporal.extent == input.extent
                                  ? view.temporal.historyBytes + view.temporal.compositionBytes
                                  : 0;
        const auto live = retained + view.ambientOcclusion.allocationBytes + view.deferredFallbackDepthBytes +
                          view.depthOfField.colorBytes + view.depthOfField.continuationBytes +
                          view.diffuseGi.imageBytes;
        const auto peak = view.diffuseGi.imageBytes ? kDeferredExtendedPeakBudget : kDeferredPeakBudget;
        fallbackBudget.maxBytes = peak - std::min(live, peak);
        limit = &fallbackBudget;
      }
      ready = prepareTemporalResources(view.temporal, view.depthTexture, input.extent, blend, limit);
      if (limit) {
        view.deferredFallbackDepthBytes = std::max(view.deferredFallbackDepthBytes, view.temporal.depthBytes);
      }
    }
    if (ready) {
      if (view.temporal.scene != input.sceneGeneration || view.temporal.cameraIdentity != input.cameraIdentity ||
          view.temporal.source != input.temporalSource ||
          view.temporal.previousProjection != out.beautyCamera.projection ||
          view.temporal.content != out.temporalContentDigest || input.environmentUploadingThisFrame ||
          temporalCut(view.temporal.previousWorld, input.camera.worldMatrix, view.temporal.previousView,
                      out.beautyCamera.view)) {
        view.temporal.valid = false;
      }
      if (view.temporal.valid) {
        const unsigned index = view.temporal.sample % 8U + 1U;
        out.jitter = {kTemporalJitterAmplitude * (temporalHalton(index, 2) - 0.4453125f),
                      kTemporalJitterAmplitude * (temporalHalton(index, 3) - 0.5000000f)};
        out.beautyCamera.projection[8] -= 2.0f * out.jitter[0] / static_cast<float>(input.extent.width);
        out.beautyCamera.projection[9] -= 2.0f * out.jitter[1] / static_cast<float>(input.extent.height);
      } else {
        view.temporal.sample = 0;
      }
      out.temporal.emplace(temporalInput(view.temporal, out.beautyCamera, temporalExposure));
    }
  } else if (view.temporal.history[0] || view.temporal.unavailable) {
    view.temporal = {};
  }

  const auto retainedEffects = (input.enableDeferredPath && !deferredFrame)
                                   ? view.temporal.historyBytes + view.temporal.compositionBytes +
                                         view.deferredFallbackDepthBytes + view.depthOfField.colorBytes +
                                         view.depthOfField.continuationBytes
                                   : 0;
  const auto fallbackPeak = view.diffuseGi.imageBytes ? kDeferredExtendedPeakBudget : kDeferredPeakBudget;
  const auto fallbackAoRoom = fallbackPeak - std::min(retainedEffects + view.diffuseGi.imageBytes, fallbackPeak);
  bool changedTemporalAo = false;

  const bool forwardProbeWorldRequested =
      !(input.enableDeferredPath && deferredFrame) && input.effects.diffuseGiMode == DiffuseGiMode::ProbeWorld &&
      input.diffuseGiSurfaceCache != nullptr && !input.diffuseGiSurfaceCache->bomWords.empty();

  if (input.effects.ambientOcclusion && !(input.enableDeferredPath && deferredFrame) && !forwardProbeWorldRequested) {
    if (auto prepared = prepareAmbientOcclusion(
            view.ambientOcclusion, view.ambientOcclusionDraws, input.drawItems, out.beautyCamera, input.extent,
            out.localShadow.has_value(), false,
            (input.enableDeferredPath && input.renderPathRequest == RenderPath::Deferred) ? &fallbackAoRoom : nullptr,
            input.effects.ambientOcclusionParams)) {
      out.ambientOcclusion.emplace(*prepared);
    }
  }
  if (input.enableDeferredPath) {
    if (deferredFrame && view.deferredLive.ao.halfImage) {
      out.ambientOcclusion.emplace(ambientOcclusionInput(view.deferredLive.ao, out.beautyCamera, input.extent, {},
                                                         view.deferredAoDraws.depthCasters,
                                                         input.effects.ambientOcclusionParams));
    }
    if (input.renderPathRequest == RenderPath::Deferred) {
      const auto disposition = describeAo(input.effects.ambientOcclusion,
                                          out.ambientOcclusion ? &*out.ambientOcclusion : nullptr);
      if (input.effects.temporalAntialiasing) {
        changedTemporalAo = view.temporal.aoDisposition != disposition;
        view.temporal.aoDisposition = disposition;
      }
      if (view.liveAoDisposition != disposition) {
        ATLANTIS_LOG_INFO("AO path view=live route={} requested={} depth={} ao_bytes={}",
                          deferredFrame ? "deferred" : "forward", input.effects.ambientOcclusion ? "on" : "off",
                          disposition,
                          deferredFrame ? view.deferredLive.ao.allocationBytes : view.ambientOcclusion.allocationBytes);
        view.liveAoDisposition = disposition;
      }
      const auto temporalDisposition = out.temporal ? std::string_view{"active"}
                                                    : (input.effects.temporalAntialiasing ? view.temporal.refusal
                                                                                          : std::string_view{"off"});
      if (view.liveTemporalDisposition != temporalDisposition) {
        ATLANTIS_LOG_INFO("TAA path view=live route={} requested={} effective={} reason={} history_bytes={}",
                          deferredFrame ? "deferred" : "forward", input.effects.temporalAntialiasing ? "on" : "off",
                          out.temporal ? "active" : "off", temporalDisposition, view.temporal.historyBytes);
        view.liveTemporalDisposition = temporalDisposition;
      }
    }
  }
  if ((!input.effects.ambientOcclusion || forwardProbeWorldRequested) &&
      (view.ambientOcclusion.depth || view.ambientOcclusion.unavailable)) {
    view.ambientOcclusion.retire();
    view.ambientOcclusionDraws = {};
  }

  rhi::AllocationLimit* giLimit = nullptr;
  rhi::AllocationLimit fallbackGiBudget{};
  if (input.enableDeferredPath && !deferredFrame && input.effects.screenSpaceDiffuseGi &&
      input.renderPathRequest == RenderPath::Deferred) {
    const auto retained = retainedEffects + view.ambientOcclusion.allocationBytes + view.diffuseGi.imageBytes;
    fallbackGiBudget.maxBytes = kDeferredExtendedPeakBudget - std::min(retained, kDeferredExtendedPeakBudget);
    giLimit = &fallbackGiBudget;
  }
  if (input.effects.screenSpaceDiffuseGi && !(input.enableDeferredPath && deferredFrame) &&
      !forwardProbeWorldRequested) {
    if (auto prepared = prepareDiffuseGi(
            view.diffuseGi, view.diffuseGiDraws, view.depthTexture, input.drawItems, out.beautyCamera, input.extent,
            out.ambientOcclusion ? &*out.ambientOcclusion : nullptr, out.localShadow.has_value(),
            out.temporal.has_value(), false, giLimit, input.hasVfxParticles)) {
      out.diffuseGi.emplace(*prepared);
    }
  }
  out.effectiveDiffuseGi = out.diffuseGi.has_value();
  if (input.enableDeferredPath) {
    if (giLimit) {
      view.deferredFallbackDepthBytes = std::max(view.deferredFallbackDepthBytes, view.diffuseGi.depthBytes);
    }
    out.effectiveDiffuseGi |= deferredFrame && view.deferredLive.gi.trace[0] != nullptr;
    if (input.renderPathRequest == RenderPath::Deferred) {
      const auto disposition = out.effectiveDiffuseGi ? std::string_view{"active"}
                                                      : (!input.effects.screenSpaceDiffuseGi
                                                             ? std::string_view{"off"}
                                                             : (deferredFrame ? view.deferredLive.gi.refusal
                                                                              : view.diffuseGi.refusal));
      if (view.liveGiDisposition != disposition) {
        ATLANTIS_LOG_INFO("SSGI path view=live route={} requested={} effective={} reason={} gi_bytes={}",
                          deferredFrame ? "deferred" : "forward", input.effects.screenSpaceDiffuseGi ? "on" : "off",
                          out.effectiveDiffuseGi ? "active" : "off", disposition,
                          deferredFrame ? view.deferredLive.gi.bytes : view.diffuseGi.imageBytes);
        view.liveGiDisposition = disposition;
      }
    }
  }
  if ((!input.effects.screenSpaceDiffuseGi || forwardProbeWorldRequested) &&
      (view.diffuseGi.images[0] || view.diffuseGi.unavailable)) {
    view.diffuseGi = {};
    view.diffuseGiDraws.clear();
  }

  if (out.temporal && (view.temporal.diffuseGi != out.effectiveDiffuseGi ||
                       (input.enableDeferredPath && changedTemporalAo))) {
    view.temporal.valid = false;
    view.temporal.sample = 0;
    out.jitter = {};
    out.beautyCamera = input.camera;
    out.temporal.emplace(temporalInput(view.temporal, out.beautyCamera, temporalExposure));
    const std::array offset{out.beautyCamera.projection[8], out.beautyCamera.projection[9]};
    if (out.ambientOcclusion) {
      out.ambientOcclusion->constants.base.projectionOffset = offset;
      out.ambientOcclusion->deferredConstants.projectionOffset = offset;
    }
    if (out.diffuseGi) out.diffuseGi->constants.projection.projectionOffset = offset;
  }

  bool existingBlendTarget = out.temporal && out.temporal->composition;
  rhi::AllocationLimit* dofLimit = nullptr;
  rhi::AllocationLimit fallbackDofBudget{};
  if (input.enableDeferredPath && wantsDof && input.renderPathRequest == RenderPath::Deferred) {
    if (deferredFrame) {
      existingBlendTarget = true;
    } else {
      const auto live = retainedEffects + view.ambientOcclusion.allocationBytes + view.diffuseGi.imageBytes;
      const auto peak = view.diffuseGi.imageBytes ? kDeferredExtendedPeakBudget : kDeferredPeakBudget;
      fallbackDofBudget.maxBytes = peak - std::min(live, peak);
      dofLimit = &fallbackDofBudget;
    }
  }
  if (wantsDof) {
    if (auto prepared = prepareDepthOfField(view.depthOfField, view.depthTexture, input.extent,
                                            input.effects.depthOfField, out.beautyCamera, input.drawItems,
                                            existingBlendTarget, false, dofLimit, input.hasVfxParticles)) {
      out.depthOfField.emplace(*prepared);
    }
  }
  if (input.enableDeferredPath) {
    if (dofLimit) {
      view.deferredFallbackDepthBytes = std::max(view.deferredFallbackDepthBytes, view.depthOfField.depthBytes);
    }
    if (input.renderPathRequest == RenderPath::Deferred) {
      const auto disposition = out.depthOfField ? std::string_view{"active"}
                                                : (wantsDof ? view.depthOfField.refusal : std::string_view{"off"});
      if (view.liveDofDisposition != disposition) {
        ATLANTIS_LOG_INFO("DoF path view=live route={} requested={} effective={} reason={} dof_bytes={}",
                          deferredFrame ? "deferred" : "forward", wantsDof ? "on" : "off",
                          out.depthOfField ? "active" : "off", disposition,
                          view.depthOfField.colorBytes + view.depthOfField.continuationBytes);
        view.liveDofDisposition = disposition;
      }
    }
  }
  if (!wantsDof && (view.depthOfField.color || view.depthOfField.unavailable)) {
    view.depthOfField = {};
  }
  const bool wantsSampleableDepth = input.preserveSampleableDepth || input.effects.volumetricFog.active();
  if (wantsSampleableDepth && (!view.depthTexture || !view.depthTexture->isSampleable())) {
    auto sampled = device_->createTexture(
        {.extent = input.extent, .sampled = true, .debugName = ATL_DEBUG_NAME("scene_depth_sampled")});
    if (sampled.isOk()) {
      view.depthTexture = std::move(sampled.value());
    }
  } else if (!out.temporal && !out.diffuseGi && !out.depthOfField && view.depthTexture &&
             view.depthTexture->isSampleable() && !(input.enableDeferredPath && deferredFrame) &&
             !wantsSampleableDepth) {
    auto ordinary = device_->createTexture({.extent = input.extent, .debugName = ATL_DEBUG_NAME("scene_depth")});
    if (ordinary.isOk()) {
      view.depthTexture = std::move(ordinary.value());
      if (input.enableDeferredPath) view.deferredFallbackDepthBytes = 0;
    }
  }

  if (input.allowPlanar && (input.planarSurface != nullptr || input.waterPlanar != nullptr)) {
    std::optional<std::uint64_t> planarRoom;
    std::uint64_t planarOccupied = 0;
    bool planarDeferred = false;
    if (input.enableDeferredPath) {
      planarDeferred = deferredFrame;
      if (input.renderPathRequest == RenderPath::Deferred) {
        planarOccupied = deferredFrame
                             ? view.deferredLiveBytes + std::min(view.ordinaryDepthBytes, view.deferredLive.depthBytes)
                             : view.ambientOcclusion.allocationBytes + view.temporal.historyBytes +
                                   view.temporal.compositionBytes + view.deferredFallbackDepthBytes +
                                   view.depthOfField.colorBytes + view.depthOfField.continuationBytes +
                                   view.diffuseGi.imageBytes;
        const std::uint64_t peakCap =
            kDeferredExtendedPeakBudget +
            (deferredFrame && view.deferredLive.specularGi.bytes != 0 ? kDeferredSpecularGiBudget : std::uint64_t{0});
        planarRoom = peakCap - std::min<std::uint64_t>(planarOccupied, peakCap);
      }
    }
    const auto previousPlanarBytes = view.planarResources.allocationBytes();
    const bool useWaterPlanar = (input.planarSurface == nullptr && input.waterPlanar != nullptr);
    const PlanarSurface& activeSurface = useWaterPlanar ? input.waterPlanar->surface : *input.planarSurface;
    auto pv = preparePlanarReflection(view.planarResources, activeSurface, input.drawItems, input.camera,
                                      input.extent, false, false, planarRoom,
                                      useWaterPlanar ? input.waterPlanar : nullptr, input.lodCamera);
    if (view.livePlanarDisposition != view.planarResources.disposition ||
        previousPlanarBytes != view.planarResources.allocationBytes()) {
      reportPlanarPath("live", planarDeferred, pv.has_value(), view.planarResources, planarOccupied);
      view.livePlanarDisposition = view.planarResources.disposition;
    }
    if (pv) {
      pv->screenToUv[2] -= out.jitter[0] * pv->screenToUv[0];
      pv->screenToUv[3] -= out.jitter[1] * pv->screenToUv[1];
      out.planarView.emplace(std::move(*pv));
    }
  } else if (view.planarResources.allocationBytes() != 0) {
    view.planarResources = {};
    view.livePlanarDisposition = {};
  }

  if (!falseColorGiDebug && input.effects.bloom.strength > 0.0f && view.bloomTargets.has_value() && bloomPipelines_[0]) {
    out.bloom.emplace(BloomInput{
        .targets = *view.bloomTargets,
        .strength = input.effects.bloom.strength,
        .threshold = input.effects.bloom.threshold,
    });
    for (std::size_t i = 0; i < bloomPipelines_.size(); ++i) out.bloom->pipelines[i] = bloomPipelines_[i].get();
  }

  const bool lensActive = !falseColorGiDebug && input.effects.lens.active();
  if (lensActive) {
    out.lens.emplace(LensOutput{
        .vignetteIntensity = input.effects.lens.vignetteIntensity,
        .vignetteSmoothness = input.effects.lens.vignetteSmoothness,
        .vignetteRoundness = input.effects.lens.vignetteRoundness,
        .vignetteRounded = input.effects.lens.vignetteRounded,
        .chromaticAberrationIntensity = input.effects.lens.chromaticAberrationIntensity,
    });
  }

  if (!falseColorGiDebug && input.effects.shadowGrade.active()) {
    out.shadowGrade = prepareShadowGradeOutput(input.targetFormat, input.effects.shadowGrade, lensActive);
    if (!out.shadowGrade) {
      out.shadowGradeFailed = true;
      return out;
    }
  }

  if (!falseColorGiDebug && input.effects.lookLutTexture && input.effects.lookLutStrength > 0.0f) {
    if (auto prepared = prepareLookLutOutput(input.targetFormat, *input.effects.lookLutTexture,
                                             input.effects.lookLutStrength, input.effects.shadowGrade.active(),
                                             lensActive)) {
      out.lookLut.emplace(*prepared);
    }
  }
  if (!falseColorGiDebug && input.effects.colorGrading.active()) {
    if (auto prepared = prepareFilmicOutput(input.targetFormat, input.effects.colorGrading, out.shadowGrade.has_value(),
                                            out.lookLut.has_value(), lensActive)) {
      out.filmicOutput.emplace(*prepared);
    }
  }
  if (lensActive && !out.filmicOutput && !out.lookLut && !out.shadowGrade) {
    out.lensOutputPipeline = prepareLensOutputPipeline(input.targetFormat);
  }

  view.deferredBlendGiDraws.clear();
  view.forwardProbeGiDraws.clear();
  view.deferredMotionDraws.clear();
  if (input.enableDeferredPath && deferredFrame) {
    if (view.forwardProbeWorld.ready() || view.forwardProbeWorldAttempted) {
      view.forwardProbeWorld.retire();
      view.forwardProbeGiPipelines.clear();
      view.forwardProbeWorldAttempted = false;
    }
    // Spec 0332 / ADR 0366: evaluate moving rigid & GPU-skinned motion draws before temporal consumers prepare params.
    if (view.deferredLive.motion.ready()) {
      const auto currUnjitteredVp =
          cameraViewProjection(out.unjitteredCamera.view, out.unjitteredCamera.projection);
      std::array<float, 16> prevUnjitteredVp{};
      const bool validHistory = view.motionTracker.evaluate(
          input.drawItems, out.unjitteredCamera.view, out.unjitteredCamera.worldMatrix, input.sceneGeneration,
          input.cameraIdentity, prevUnjitteredVp, view.motionCandidatesScratch);
      view.motionTracker.stage(input.drawItems, currUnjitteredVp, out.unjitteredCamera.view,
                               out.unjitteredCamera.worldMatrix, input.sceneGeneration, input.cameraIdentity);
      if (validHistory && !view.motionCandidatesScratch.empty()) {
        const auto packRows = [](const std::array<float, 16>& m, std::array<float, 4>& r0, std::array<float, 4>& r1,
                                 std::array<float, 4>& r2) noexcept {
          r0 = {m[0], m[4], m[8], m[12]};
          r1 = {m[1], m[5], m[9], m[13]};
          r2 = {m[2], m[6], m[10], m[14]};
        };
        view.deferredMotionDraws.reserve(view.motionCandidatesScratch.size());
        for (const MotionTrackedCandidate& cand : view.motionCandidatesScratch) {
          const DrawItem& item = input.drawItems[cand.drawIndex];
          rhi::Pipeline* pipe = resolveDeferredMotionPipeline(view.deferredLive.motion, item);
          if (pipe == nullptr) continue;
          const Material& mat = *item.material;
          const bool alphaMask = mat.alphaMode() == MaterialAlphaMode::Mask && mat.sampledTexture() != nullptr &&
                                 mat.sampler() != nullptr && item.mesh->uvOffsetBytes().has_value();
          MotionDrawPushConstants push{};
          packRows(item.objectToWorld, push.currObjRow0, push.currObjRow1, push.currObjRow2);
          packRows(cand.prevObjectToWorld, push.prevObjRow0, push.prevObjRow1, push.prevObjRow2);
          push.currJointBase = cand.currJointBase;
          push.prevJointBase = cand.prevJointBase;
          push.alphaCutoff = alphaMask ? mat.alphaCutoff() : 0.0f;
          push.baseColorAlpha = mat.baseColorFactor()[3];
          push.flags = (cand.teleported ? kMotionFlagTeleportReset : 0U) | (alphaMask ? kMotionFlagAlphaMask : 0U);
          view.deferredMotionDraws.push_back(DeferredMotionDrawItem{
              .mesh = item.mesh,
              .material = item.material,
              .pipeline = pipe,
              .skinBuffer = item.skinBuffer,
              .push = push,
          });
        }
        if (!view.deferredMotionDraws.empty() && view.deferredLive.motion.cameraUniform->mappedData() != nullptr) {
          const MotionCameraUniformGpu camUbo{
              .currView = out.beautyCamera.view,
              .currProjection = out.beautyCamera.projection,
              .currUnjitteredViewProj = currUnjitteredVp,
              .prevUnjitteredViewProj = prevUnjitteredVp,
          };
          std::memcpy(view.deferredLive.motion.cameraUniform->mappedData(), &camUbo, sizeof(camUbo));
          out.deferredHasMotionVectors = true;
        }
      }
    }
    if (out.temporal) {
      out.temporal->constants.motionValid = out.deferredHasMotionVectors ? 1U : 0U;
    }
    if (view.deferredLive.ao.deferredFullRes && view.deferredLive.ao.halfImage) {
      auto& ao = view.deferredLive.ao;
      if (ao.scene != input.sceneGeneration || ao.cameraIdentity != input.cameraIdentity ||
          ao.lastRadius != input.effects.ambientOcclusionParams.radius ||
          ao.lastMaxRadiusPixels != input.effects.ambientOcclusionParams.maxRadiusPixels ||
          (out.temporal && !view.temporal.valid)) {
        ao.valid = false;
        ao.frameIndex = 0;
      }
      const bool hasPrevAo = ao.valid && ao.historyTarget != nullptr && ao.initialized[1U - ao.next];
      const bool hasPrevColor = out.temporal && out.temporal->previous != nullptr;
      const std::array<float, 16> prevClipFromView =
          hasPrevColor ? out.temporal->constants.previousClipFromCurrentView
                       : (hasPrevAo ? previousClipFromView(ao.previousClip, out.beautyCamera.view,
                                                           out.beautyCamera.worldPosition)
                                    : std::array<float, 16>{});
      ao.lastRadius = input.effects.ambientOcclusionParams.radius;
      ao.lastMaxRadiusPixels = input.effects.ambientOcclusionParams.maxRadiusPixels;
      out.ambientOcclusion.emplace(ambientOcclusionInput(
          ao, out.beautyCamera, input.extent, {}, view.deferredAoDraws.depthCasters,
          input.effects.ambientOcclusionParams, prevClipFromView, hasPrevAo));
      out.ambientOcclusion->deferredConstants.motionValid = out.deferredHasMotionVectors ? 1U : 0U;
    }
    bool nearSurfaceCacheRefreshed = false;
    if (view.deferredLive.probeWorld.ready()) {
      auto& pw = view.deferredLive.probeWorld;
      const auto* farUpload = input.diffuseGiSurfaceCache ? input.diffuseGiSurfaceCache->farCascade.get() : nullptr;
      const auto* ffUpload = input.diffuseGiSurfaceCache ? input.diffuseGiSurfaceCache->farField.get() : nullptr;
      const bool nearDirty = input.diffuseGiSurfaceCache != nullptr && !input.diffuseGiSurfaceCache->bomWords.empty() &&
                             (pw.uploadedSceneGeneration != input.diffuseGiSurfaceCache->sceneGeneration ||
                              pw.uploadedRevision != input.diffuseGiSurfaceCache->uploadRevision);
      const bool sameGenNearRefresh =
          nearDirty && pw.bomUploaded && pw.uploadedSceneGeneration == input.diffuseGiSurfaceCache->sceneGeneration &&
          pw.uploadedRevision != input.diffuseGiSurfaceCache->uploadRevision;
      const bool farDirty = pw.farCascadeEnabled && farUpload != nullptr && !farUpload->bomWords.empty() &&
                            (pw.farUploadedSceneGeneration != farUpload->sceneGeneration ||
                             pw.farUploadedRevision != farUpload->uploadRevision);
      const bool ffDirty = pw.farFieldSlotCount > 0U && ffUpload != nullptr && ffUpload->valid() &&
                           (!pw.farFieldUploaded || pw.farFieldUploadedSceneGeneration != ffUpload->sceneGeneration ||
                            pw.farFieldUploadedRevision != ffUpload->uploadRevision);
      if (pw.useSurfaceCache && (nearDirty || farDirty || ffDirty)) {
        bool uploaded = false;
        // Spec 0340 / ADR 0374: prefer zero-waitIdle in-frame RenderGraph Near upload on same-generation refreshes.
        if (sameGenNearRefresh && !farDirty && !ffDirty &&
            pw.config.romaResolution == input.diffuseGiSurfaceCache->config.romaResolution) {
          uploaded = pw.stageInFrameNearUpload(*device_, *input.diffuseGiSurfaceCache);
        }
        if (!uploaded) {
          uploaded = pw.uploadSceneSurfaceCache(*device_, *input.diffuseGiSurfaceCache);
        }
        if (!uploaded) {
          ATLANTIS_LOG_WARN("ProbeWorld surface-cache upload failed for scene generation {}",
                            input.diffuseGiSurfaceCache->sceneGeneration);
        } else if (sameGenNearRefresh) {
          nearSurfaceCacheRefreshed = true;
        }
      }
      if (pw.useSurfaceCache) {
        const auto pwLightChange =
            (input.diffuseGiLightingChange == DiffuseGiLightingChange::None && nearSurfaceCacheRefreshed)
                ? DiffuseGiLightingChange::Continuous
                : input.diffuseGiLightingChange;
        pw.applyLightingChange(pwLightChange);
        pw.writeAreaLights(input.diffuseGiAreaLights);
        const bool hasSky = input.hasEnvironment && !input.effects.blackSkyBackground;
        const float worldBlend = pw.dynamicLightingActive ? 0.55f : 0.75f;
        const float farBlend = pw.dynamicLightingActive ? 0.55f : 0.80f;
        pw.writeParams(pw.makeSceneParams(hasSky, worldBlend, -1.0f));
        if (pw.farCascadeEnabled) {
          pw.writeFarParams(pw.makeFarSceneParams(hasSky, farBlend, -1.0f));
        }
        pw.writeFarFieldParams(input.diffuseGiFarFieldLighting, hasSky);
      }
      if (pw.surfelEnabled) {
        if (pw.lastSceneGeneration != input.sceneGeneration) {
          pw.resetSurfelPool();
        }
        pw.updateSurfelDynamicBodies(input.drawItems, input.sceneGeneration);
        pw.writeSurfelParams(pw.makeSurfelParams(out.beautyCamera.view, out.beautyCamera.projection,
                                                 out.beautyCamera.worldPosition, input.sceneGeneration, -1.0f, 1.0f,
                                                 out.deferredHasMotionVectors));
      } else if (pw.screenProbeEnabled) {
        if (pw.lastSceneGeneration != input.sceneGeneration || pw.lastCameraIdentity != input.cameraIdentity ||
            (pw.hasPreviousViewProj &&
             temporalCut(pw.previousCameraWorld, out.unjitteredCamera.worldMatrix, pw.previousView,
                         out.unjitteredCamera.view))) {
          pw.resetScreenHistory();
        }
        const std::uint32_t screenRays = pw.useSurfaceCache ? 16U : 8U;
        const float screenBlend = pw.dynamicLightingActive ? 0.55f : 0.70f;
        pw.writeScreenParams(pw.makeScreenParams(out.beautyCamera.view, out.beautyCamera.projection,
                                                 out.beautyCamera.worldPosition, true, screenRays, screenBlend));
      }
      out.deferredHasProbeWorldGi = true;
      // Spec 0320 / ADR 0354: lazily cache per-Material WorldProbe GI pipelines for Blend PbrDirectLit meshes.
      view.deferredBlendGiDraws.assign(input.drawItems.size(), nullptr);
      for (std::size_t i = 0; i < input.drawItems.size(); ++i) {
        const DrawItem& item = input.drawItems[i];
        if (item.skinBuffer != nullptr || (out.planarView.has_value() && item.planarReceiver)) continue;
        const Material& mat = *item.material;
        if (mat.alphaMode() != MaterialAlphaMode::Blend ||
            mat.pushConstantLayout() != MaterialPushConstantLayout::PbrDirectLit) {
          continue;
        }
        const bool hasLs = out.localShadow.has_value() && item.localShadowPipeline != nullptr;
        const BlendGiPipelineKey key{&mat, hasLs, item.omitEnvironmentSpecular};
        auto [it, inserted] = view.deferredBlendGiPipelines.try_emplace(key);
        if (inserted) {
          std::uint32_t unusedBinding = 0;
          MaterialVariantRequest req{};
          req.transparentProbeGi = MaterialVariantRequest::TransparentProbeGi{
              .localShadow = hasLs,
              .omitSpecular = item.omitEnvironmentSpecular,
          };
          it->second = buildMaterialVariantPipeline(mat, req, unusedBinding);
        }
        view.deferredBlendGiDraws[i] = it->second.get();
      }
    } else if (view.deferredLive.gi.trace[0]) {
      view.deferredBlendGiDraws.clear();
      auto& gi = view.deferredLive.gi;
      if (gi.scene != input.sceneGeneration || gi.cameraIdentity != input.cameraIdentity ||
          (out.temporal && !view.temporal.valid)) {
        gi.valid = false;
        gi.frameIndex = 0;
      }
      const bool hasPrevGi = gi.valid && gi.trace[1U - gi.next] != nullptr && gi.initialized[1U - gi.next];
      const bool hasPrevColor = out.temporal && out.temporal->previous != nullptr;
      const std::array<float, 16> prevClipFromView =
          hasPrevColor ? out.temporal->constants.previousClipFromCurrentView
                       : (hasPrevGi ? previousClipFromView(gi.previousClip, out.beautyCamera.view,
                                                           out.beautyCamera.worldPosition)
                                    : std::array<float, 16>{});
      out.deferredGiConstants = deferredDiffuseGiConstants(
          out.beautyCamera, input.extent, prevClipFromView, std::exp2(input.effects.exposureCompensationEv),
          gi.frameIndex, hasPrevGi, hasPrevColor);
      out.deferredHasGi = true;
    }
    if (view.deferredLive.specularGi.ready()) {
      auto& sg = view.deferredLive.specularGi;
      sg.applyLightingChange(input.diffuseGiLightingChange);
      if (nearSurfaceCacheRefreshed) sg.pulseDynamicLighting(6U);
      if (sg.lastSceneGeneration != input.sceneGeneration || sg.lastCameraIdentity != input.cameraIdentity ||
          (out.temporal && !view.temporal.valid) ||
          (sg.hasPreviousViewProj &&
           temporalCut(sg.previousCameraWorld, out.unjitteredCamera.worldMatrix, sg.previousView,
                       out.unjitteredCamera.view))) {
        sg.resetHistory();
      }
      const bool hasPrevColor = out.temporal && out.temporal->previous != nullptr;
      const std::array<float, 16> prevClipFromView =
          hasPrevColor
              ? out.temporal->constants.previousClipFromCurrentView
              : (sg.hasPreviousViewProj
                     ? previousClipFromView(sg.previousViewProj, out.beautyCamera.view, out.beautyCamera.worldPosition)
                     : std::array<float, 16>{});
      const bool hasWorldCache = out.deferredHasProbeWorldGi && view.deferredLive.probeWorld.ready() &&
                                 view.deferredLive.probeWorld.useSurfaceCache;
      const bool hasFarCascade = hasWorldCache && view.deferredLive.probeWorld.farCascadeEnabled;
      const bool hasSky = input.hasEnvironment && !input.effects.blackSkyBackground;
      const bool hasPrevSpec = sg.hasPreviousViewProj && !sg.resetHistoryPending && sg.historyInitialized[1U - sg.next];
      sg.writeParams(sg.makeParams(out.beautyCamera.view, out.beautyCamera.projection, prevClipFromView,
                                   out.beautyCamera.worldPosition, std::exp2(input.effects.exposureCompensationEv),
                                   hasWorldCache, hasFarCascade, hasSky, hasPrevSpec, hasPrevColor, -1.0f,
                                   out.deferredHasMotionVectors));
      out.deferredSpecularComposePush =
          sg.makeComposePush(out.beautyCamera.projection, input.hasEnvironment, out.ambientOcclusion.has_value(),
                             input.effects.blackSkyBackground, specularGiDebugModeFor(input.effects.giDebugView));
      out.deferredHasSpecularGi = true;
    }
    out.probeWorldDebugMode = worldProbeDebugModeFor(input.effects.giDebugView);
    out.specularGiDebugMode = specularGiDebugModeFor(input.effects.giDebugView);
    auto inverseProjection = inverseRelativeProjection(out.beautyCamera.view, out.beautyCamera.projection);
    if (out.jitter != std::array<float, 2>{}) {
      inverseProjection = offsetRelativeProjection(inverseProjection, out.beautyCamera.projection);
    }
    out.deferredConstants = DeferredFrameConstants{
        inverseProjection,
        {1.0f / static_cast<float>(input.extent.width), 1.0f / static_cast<float>(input.extent.height)},
        0u,
        0u,
        {input.effects.contactShadows.strength, input.effects.contactShadows.lengthMeters,
         input.effects.contactShadows.thicknessMeters, input.effects.contactShadows.distanceScale},
        {input.effects.waterWetness.waterLevelY, input.effects.waterWetness.heightMeters,
         input.effects.waterWetness.darkening, input.effects.waterWetness.roughnessCap},
        {input.effects.waterWetness.minX, input.effects.waterWetness.minZ,
         input.effects.waterWetness.maxX, input.effects.waterWetness.maxZ},
    };
  } else {
    // Spec 0345 / ADR 0379: Forward-path Near-only ProbeWorld GI (Android & desktop Forward Low; 0 B when Off).
    const bool wantsForwardProbeGi = input.effects.diffuseGiMode == DiffuseGiMode::ProbeWorld &&
                                     input.diffuseGiSurfaceCache != nullptr &&
                                     !input.diffuseGiSurfaceCache->bomWords.empty() &&
                                     !out.ambientOcclusion.has_value() && !out.diffuseGi.has_value();
    if (wantsForwardProbeGi) {
      const std::uint32_t reqFwdFarFieldSlots =
          input.diffuseGiSurfaceCache->farField != nullptr ? input.diffuseGiSurfaceCache->farField->packedSlotCount()
                                                           : 0U;
      if (view.forwardProbeWorld.ready() &&
          (view.forwardProbeWorld.config.romaResolution != input.diffuseGiSurfaceCache->config.romaResolution ||
           view.forwardProbeWorld.config.gridDims != input.diffuseGiSurfaceCache->config.gridDims ||
           view.forwardProbeWorld.farFieldSlotCount != reqFwdFarFieldSlots)) {
        view.forwardProbeWorld.retire();
        view.forwardProbeWorldAttempted = false;
      }
      if (!view.forwardProbeWorld.ready() && !view.forwardProbeWorldAttempted) {
        view.forwardProbeWorldAttempted = true;
        const unsigned fwdLighting = (input.hasEnvironment ? 1U : 0U) | (out.localShadow.has_value() ? 2U : 0U);
        if (view.forwardProbeWorld.prepare(*device_, shaders_, input.extent, input.diffuseGiSurfaceCache->config,
                                           fwdLighting, false, kDeferredGiBudget, false, false, nullptr, false, 0U, 0U,
                                           true, reqFwdFarFieldSlots)) {
          view.forwardProbeWorld.staggeredStride = 6U;
        }
        ATLANTIS_LOG_INFO(
            "Forward ProbeWorld GI preparation gi_bytes={} roma={} probes={}x{}x{} far_field_slots={} reason={}",
            view.forwardProbeWorld.bytes, input.diffuseGiSurfaceCache->config.romaResolution,
            input.diffuseGiSurfaceCache->config.gridDims[0], input.diffuseGiSurfaceCache->config.gridDims[1],
            input.diffuseGiSurfaceCache->config.gridDims[2], reqFwdFarFieldSlots,
            view.forwardProbeWorld.refusal.empty() ? "ready" : view.forwardProbeWorld.refusal);
      }
      if (view.forwardProbeWorld.ready()) {
        auto& pw = view.forwardProbeWorld;
        bool nearSurfaceCacheRefreshed = false;
        const auto* ffUpload = input.diffuseGiSurfaceCache->farField.get();
        const bool nearDirty = pw.uploadedSceneGeneration != input.diffuseGiSurfaceCache->sceneGeneration ||
                               pw.uploadedRevision != input.diffuseGiSurfaceCache->uploadRevision;
        const bool sameGenNearRefresh =
            nearDirty && pw.bomUploaded && pw.uploadedSceneGeneration == input.diffuseGiSurfaceCache->sceneGeneration &&
            pw.uploadedRevision != input.diffuseGiSurfaceCache->uploadRevision;
        const bool ffDirty = pw.farFieldSlotCount > 0U && ffUpload != nullptr && ffUpload->valid() &&
                             (!pw.farFieldUploaded || pw.farFieldUploadedSceneGeneration != ffUpload->sceneGeneration ||
                              pw.farFieldUploadedRevision != ffUpload->uploadRevision);
        if (nearDirty || ffDirty) {
          bool uploaded = false;
          if (sameGenNearRefresh && !ffDirty &&
              pw.config.romaResolution == input.diffuseGiSurfaceCache->config.romaResolution) {
            uploaded = pw.stageInFrameNearUpload(*device_, *input.diffuseGiSurfaceCache);
          }
          if (!uploaded) {
            uploaded = pw.uploadSceneSurfaceCache(*device_, *input.diffuseGiSurfaceCache);
          }
          if (!uploaded) {
            ATLANTIS_LOG_WARN("Forward ProbeWorld surface-cache upload failed for scene generation {}",
                              input.diffuseGiSurfaceCache->sceneGeneration);
          } else if (sameGenNearRefresh) {
            nearSurfaceCacheRefreshed = true;
          }
        }
        const auto pwLightChange =
            (input.diffuseGiLightingChange == DiffuseGiLightingChange::None && nearSurfaceCacheRefreshed)
                ? DiffuseGiLightingChange::Continuous
                : input.diffuseGiLightingChange;
        pw.applyLightingChange(pwLightChange);
        pw.writeAreaLights(input.diffuseGiAreaLights);
        const bool hasSky = input.hasEnvironment && !input.effects.blackSkyBackground;
        const float worldBlend = pw.dynamicLightingActive ? 0.55f : 0.75f;
        pw.forwardDebugBits = forwardDebugBitsFor(input.effects.giDebugView);
        pw.writeParams(pw.makeSceneParams(hasSky, worldBlend, -1.0f));
        pw.writeFarFieldParams(input.diffuseGiFarFieldLighting, hasSky);
        out.probeWorldDebugMode = worldProbeDebugModeFor(input.effects.giDebugView);
        out.forwardHasProbeWorldGi = true;
        view.forwardProbeGiDraws.assign(input.drawItems.size(), nullptr);
        for (std::size_t i = 0; i < input.drawItems.size(); ++i) {
          const DrawItem& item = input.drawItems[i];
          if (item.skinBuffer != nullptr || (out.planarView.has_value() && item.planarReceiver)) continue;
          const Material& mat = *item.material;
          if (mat.pushConstantLayout() != MaterialPushConstantLayout::PbrDirectLit) continue;
          const bool hasLs = out.localShadow.has_value() && item.localShadowPipeline != nullptr;
          const BlendGiPipelineKey key{&mat, hasLs, item.omitEnvironmentSpecular};
          auto [it, inserted] = view.forwardProbeGiPipelines.try_emplace(key);
          if (inserted) {
            std::uint32_t unusedBinding = 0;
            MaterialVariantRequest req{};
            req.transparentProbeGi = MaterialVariantRequest::TransparentProbeGi{
                .localShadow = hasLs,
                .omitSpecular = item.omitEnvironmentSpecular,
            };
            it->second = buildMaterialVariantPipeline(mat, req, unusedBinding);
          }
          view.forwardProbeGiDraws[i] = it->second.get();
        }
      }
    } else if (view.forwardProbeWorld.ready() || view.forwardProbeWorldAttempted) {
      view.forwardProbeWorld.retire();
      view.forwardProbeGiPipelines.clear();
      view.forwardProbeWorldAttempted = false;
    }
  }

  if (input.effects.volumetricFog.active() && view.depthTexture && view.depthTexture->isSampleable()) {
    const auto targetGrid = computeVolumetricFogGridDims(input.extent);
    const bool needsPrepare = !view.volumetricFog.ready() ||
                              view.volumetricFog.grid.x != targetGrid.x ||
                              view.volumetricFog.grid.y != targetGrid.y;
    if (needsPrepare && !view.volumetricFog.unavailable) {
      if (view.volumetricFog.prepare(*device_, shaders_, input.extent, false)) {
        ATLANTIS_LOG_INFO("VolumetricFog prepared grid={}x{}x{} bytes={}", view.volumetricFog.grid.x,
                          view.volumetricFog.grid.y, view.volumetricFog.grid.z, view.volumetricFog.bytes);
      } else {
        ATLANTIS_LOG_INFO("VolumetricFog unavailable reason={}", view.volumetricFog.refusal);
      }
    }
    if (view.volumetricFog.ready() && !falseColorGiDebug) {
      const bool hasWorldProbe = out.deferredHasProbeWorldGi || out.forwardHasProbeWorldGi;
      const bool hasBom = (out.deferredHasProbeWorldGi && view.deferredLive.probeWorld.useSurfaceCache &&
                           view.deferredLive.probeWorld.bomUploaded) ||
                          (out.forwardHasProbeWorldGi && view.forwardProbeWorld.useSurfaceCache &&
                           view.forwardProbeWorld.bomUploaded);
      out.volumetricFog.emplace(view.volumetricFog.prepareFrame(
          input.effects.volumetricFog, out.unjitteredCamera, input.extent, input.hasDirectionalLight,
          out.localShadow.has_value(), hasWorldProbe, input.effects.blackSkyBackground, input.sceneGeneration,
          input.cameraIdentity, /*allowTemporal=*/true, hasBom));
    }
  } else if (view.volumetricFog.ready() || view.volumetricFog.unavailable) {
    view.volumetricFog.retire();
  }

  const auto unjitteredClip = cameraViewProjection(out.unjitteredCamera.view, out.unjitteredCamera.projection);
  out.primaryFrustumClip = out.temporal
                               ? temporalFrustumClip(unjitteredClip, static_cast<float>(input.extent.width),
                                                     static_cast<float>(input.extent.height))
                               : unjitteredClip;

  // Spec 0358 / ADR 0392 D2: populate zero-allocation live GI telemetry snapshot.
  {
    LiveViewGiStats& gs = out.giStats;
    gs.deferredActive = out.deferredActive;
    gs.qualityTier = input.effects.giQualityTier;
    gs.diffuseMode = input.effects.diffuseGiMode;
    gs.specularMode = input.effects.specularGiMode;
    gs.debugView = input.effects.giDebugView;
    gs.areaLightCount = static_cast<std::uint32_t>(input.diffuseGiAreaLights.size());
    const ProbeWorldGiResources* activePw = nullptr;
    if (out.deferredHasProbeWorldGi && view.deferredLive.probeWorld.ready()) {
      activePw = &view.deferredLive.probeWorld;
    } else if (out.forwardHasProbeWorldGi && view.forwardProbeWorld.ready()) {
      activePw = &view.forwardProbeWorld;
      gs.activeFlags |= (1U << 5U);
    }
    if (activePw != nullptr) {
      gs.diffuseGiVramBytes = activePw->bytes;
      gs.nearRomaResolution = activePw->config.romaResolution;
      gs.nearSurfaceRecords = activePw->surfaceRecordCount;
      gs.farSurfaceRecords = activePw->farSurfaceRecordCount;
      gs.farFieldDimX = activePw->farFieldUploaded ? activePw->farFieldDimX : 0U;
      gs.farFieldDimZ = activePw->farFieldUploaded ? activePw->farFieldDimZ : 0U;
      gs.farFieldSlots = activePw->farFieldSlotCount;
      gs.surfelCapacity = activePw->surfelEnabled ? activePw->surfelMaxCount : 0U;
      if (activePw->useSurfaceCache && activePw->bomUploaded) gs.activeFlags |= (1U << 0U);
      if (activePw->farCascadeEnabled) gs.activeFlags |= (1U << 1U);
      if (activePw->farFieldUploaded && activePw->farFieldDimX >= 4U) gs.activeFlags |= (1U << 2U);
      if (activePw->surfelEnabled) gs.activeFlags |= (1U << 3U);
    }
    if (out.deferredHasSpecularGi && view.deferredLive.specularGi.ready()) {
      gs.specularGiVramBytes = view.deferredLive.specularGi.bytes;
      gs.activeFlags |= (1U << 4U);
    }
  }

  return out;
}

FrameEndStates SceneRenderPipeline::recordLiveView(SceneRenderView& view, const PreparedLiveView& prepared,
                                                   rhi::CommandList& commandList, rhi::RenderTarget& colorTarget,
                                                   const LiveViewRecordBindings& bindings) {
  std::optional<DeferredDiffuseGiInput> deferredGi;
  std::optional<DeferredProbeWorldGiInput> deferredProbeWorldGi;
  std::optional<DeferredSpecularGiInput> deferredSpecularGi;
  std::optional<DeferredMotionVectorsInput> deferredMotion;
  std::optional<DeferredTerrainBaseBlendInput> deferredTerrainBlend;
  std::optional<DeferredFrameInput> deferredBuilt;
  if (!bindings.deferredOverride && prepared.deferredActive && view.deferredLive.resolve) {
    if (prepared.deferredHasProbeWorldGi && view.deferredLive.probeWorld.ready()) {
      deferredProbeWorldGi.emplace(view.deferredLive.probeWorld.makeFrameInput(prepared.probeWorldDebugMode));
    } else if (prepared.deferredHasGi && view.deferredLive.gi.trace[0]) {
      auto& gi = view.deferredLive.gi;
      const std::uint32_t curr = gi.next;
      const std::uint32_t prev = 1U - curr;
      const bool hasPrevGi = gi.valid && gi.trace[prev] != nullptr && gi.initialized[prev];
      rhi::HdrColorTarget* prevColor =
          (prepared.temporal && prepared.temporal->previous) ? prepared.temporal->previous : nullptr;
      deferredGi.emplace(DeferredDiffuseGiInput{
          .trace = *gi.trace[curr],
          .previousTrace = hasPrevGi ? gi.trace[prev].get() : nullptr,
          .previousColor = prevColor,
          .composition = *gi.composition,
          .tracePipeline = *gi.tracePipeline,
          .compositionPipeline = *gi.compositionPipeline,
          .linearSampler = gi.linearSampler.get(),
          .traceIncoming = gi.initialized[curr] ? rhi::ResourceState::ShaderRead : rhi::ResourceState::Undefined,
          .constants = prepared.deferredGiConstants,
      });
    }
    if (prepared.deferredHasSpecularGi && view.deferredLive.specularGi.ready() &&
        prepared.probeWorldDebugMode == WorldProbeDebugMode::Final) {
      auto composePush = prepared.deferredSpecularComposePush;
      composePush.flagsAndDebug[1] = static_cast<std::uint32_t>(prepared.specularGiDebugMode);
      deferredSpecularGi.emplace(view.deferredLive.specularGi.makeFrameInput(composePush));
    }
    std::array<rhi::HdrColorTarget*, 3> records{};
    std::ranges::transform(view.deferredLive.records, records.begin(), [](const auto& ptr) { return ptr.get(); });
    const auto receivers = prepared.ambientOcclusion ? std::span<const std::uint8_t>(view.deferredAoDraws.receivers)
                                                     : std::span<const std::uint8_t>{};
    const auto blendGi = deferredProbeWorldGi ? std::span<rhi::Pipeline* const>(view.deferredBlendGiDraws)
                                              : std::span<rhi::Pipeline* const>{};
    rhi::HdrColorTarget* deferredBlendTarget =
        view.deferredLive.blend ? view.deferredLive.blend.get()
                                : (view.deferredLive.hasBlend ? view.hdrColorTarget.get() : nullptr);
    if (prepared.deferredHasMotionVectors && view.deferredLive.motion.ready() && !view.deferredMotionDraws.empty()) {
      deferredMotion.emplace(DeferredMotionVectorsInput{
          .target = *view.deferredLive.motion.target,
          .cameraUniform = *view.deferredLive.motion.cameraUniform,
          .jointPaletteBuffer = bindings.skinJointPaletteBuffer,
          .draws = view.deferredMotionDraws,
      });
    }
    if (bindings.terrainBaseBlend != nullptr) {
      deferredTerrainBlend.emplace(*bindings.terrainBaseBlend);
      deferredTerrainBlend->constants.inverseRelativeProjection =
          prepared.deferredConstants.inverseRelativeProjection;
      deferredTerrainBlend->constants.inverseExtent = prepared.deferredConstants.inverseExtent;
    }
    deferredBuilt.emplace(DeferredFrameInput{
        records, *view.deferredLive.resolve, *view.deferredLive.sampler, prepared.deferredConstants,
        deferredBlendTarget, view.deferredLive.copy.get(), true, receivers,
        deferredGi ? &*deferredGi : nullptr,
        deferredProbeWorldGi ? &*deferredProbeWorldGi : nullptr,
        deferredSpecularGi ? &*deferredSpecularGi : nullptr,
        blendGi,
        deferredMotion ? &*deferredMotion : nullptr,
        deferredTerrainBlend ? &*deferredTerrainBlend : nullptr,
        bindings.foliageScatter,
        bindings.deferredPbrDecals});
  }
  const DeferredFrameInput* deferredInput =
      bindings.deferredOverride ? bindings.deferredOverride : (deferredBuilt ? &*deferredBuilt : nullptr);
  std::optional<DeferredProbeWorldGiInput> forwardProbeWorldGi;
  if (!deferredInput && prepared.forwardHasProbeWorldGi && view.forwardProbeWorld.ready()) {
    forwardProbeWorldGi.emplace(view.forwardProbeWorld.makeFrameInput(prepared.probeWorldDebugMode));
  }
  std::array<rhi::HdrColorTarget*, 8> transientPoolSlots{};
  std::size_t transientPoolCount = 0;
  auto pushPoolSlot = [&](rhi::HdrColorTarget* ptr) {
    if (ptr == nullptr || transientPoolCount >= transientPoolSlots.size()) return;
    for (std::size_t i = 0; i < transientPoolCount; ++i) {
      if (transientPoolSlots[i] == ptr) return;
    }
    transientPoolSlots[transientPoolCount++] = ptr;
  };
  if (deferredInput != nullptr) {
    for (rhi::HdrColorTarget* rec : deferredInput->records) pushPoolSlot(rec);
    pushPoolSlot(view.hdrColorTarget.get());
    if (deferredInput->diffuseGi != nullptr) pushPoolSlot(&deferredInput->diffuseGi->composition);
    if (deferredInput->specularGi != nullptr) pushPoolSlot(&deferredInput->specularGi->composition);
    if (deferredInput->pbrDecals != nullptr && !deferredInput->pbrDecals->batches.empty()) {
      for (rhi::HdrColorTarget* db : deferredInput->pbrDecals->dbufferTargets) {
        if (transientPoolCount >= 6U) break;
        pushPoolSlot(db);
      }
    }
  } else if (view.hdrColorTarget) {
    transientPoolSlots[transientPoolCount++] = view.hdrColorTarget.get();
    const bool forwardNeedsSecondHdr =
        prepared.bloom.has_value() || prepared.depthOfField.has_value() || prepared.temporal.has_value() ||
        prepared.diffuseGi.has_value() || bindings.projectedDecals != nullptr || bindings.waterSurfaces != nullptr ||
        (bindings.vfxParticles != nullptr &&
         (bindings.vfxParticles->hasSoftVfx() || bindings.vfxParticles->hasGpuComputeVfx()));
    if (forwardNeedsSecondHdr) {
      if (!view.transientHdrExtra || !(view.transientHdrExtra->extent() == view.hdrColorTarget->extent())) {
        auto extra = device_->createHdrColorTarget(
            {.extent = view.hdrColorTarget->extent(), .debugName = ATL_DEBUG_NAME("transient_hdr_pool_1")});
        if (extra.isOk()) view.transientHdrExtra = std::move(extra.value());
      }
      if (view.transientHdrExtra) transientPoolSlots[transientPoolCount++] = view.transientHdrExtra.get();
    }
  }
  const std::optional<InstancingInput> instancing = prepareInstancing(view, prepared, bindings);
  const std::optional<SkinningInput> skinning = prepareSkinning(view, prepared, bindings);
  return renderer_.drawFrame(commandList, FrameRenderParams{
      .colorTarget = colorTarget,
      .depthTarget = *view.depthTexture,
      .cameraUniformBuffer = bindings.cameraUniformBuffer,
      .drawItems = bindings.drawItems,
      .finalColorState = bindings.finalColorState,
      .hdrColorTarget = *view.hdrColorTarget,
      .fullscreenTriangleVertexBuffer = *fullscreenTriangleVertexBuffer_,
      .fullscreenTriangleIndexBuffer = *fullscreenTriangleIndexBuffer_,
      .outputTransformPipeline = prepared.lensOutputPipeline ? *prepared.lensOutputPipeline
                                                             : bindings.outputTransformPipeline,
      .outputTransformSampler = *outputTransformSampler_,
      .outputTransformExposureCompensationEv = prepared.falseColorGiDebug ? 0.0f : bindings.exposureCompensationEv,
      .environmentLighting = bindings.environmentLighting,
      .skyPipeline = skyPipeline_.get(),
      .shadowMap = *shadowMap_,
      .shadowMapSampler = *shadowMapSampler_,
      .shadowCastPipeline = *shadowCastPipeline_,
      .shadowLightSpaceBuffer = *shadowLightSpaceBuffer_,
      .shadowCasterDrawItems = bindings.shadowCasterDrawItems,
      .cameraWorldPosition = prepared.unjitteredCamera.worldPosition,
      .bloom = prepared.bloom ? &*prepared.bloom : nullptr,
      .localShadow = prepared.localShadow ? &*prepared.localShadow : nullptr,
      .planar = bindings.planar,
      .shadowGrade = prepared.shadowGrade ? &*prepared.shadowGrade : nullptr,
      .ambientOcclusion = prepared.ambientOcclusion ? &*prepared.ambientOcclusion : nullptr,
      .temporal = prepared.temporal ? &*prepared.temporal : nullptr,
      .diffuseGi = prepared.diffuseGi ? &*prepared.diffuseGi : nullptr,
      .lookLut = prepared.lookLut ? &*prepared.lookLut : nullptr,
      .depthOfField = prepared.depthOfField ? &*prepared.depthOfField : nullptr,
      .deferred = deferredInput,
      .lens = prepared.lens ? &*prepared.lens : nullptr,
      .blackSkyBackground = bindings.blackSkyBackground,
      .opaqueOnly = bindings.opaqueOnly,
      .primaryFrustumClip = prepared.primaryFrustumClip,
      .shadowFrustumClip = bindings.shadowFrustumClip,
      .directionalCascades = bindings.directionalCascades,
      .instancing = instancing ? &*instancing : nullptr,
      .skinning = skinning ? &*skinning : nullptr,
      .projectedDecals = bindings.projectedDecals,
      .waterSurfaces = bindings.waterSurfaces,
      .lodCamera = bindings.lodCamera,
      .vfxParticles = bindings.vfxParticles,
      .wind = bindings.wind,
      .transientHdrPool =
          (transientPoolCount >= (deferredInput != nullptr ? 4U : 2U))
              ? std::span<rhi::HdrColorTarget* const>(transientPoolSlots.data(), transientPoolCount)
              : std::span<rhi::HdrColorTarget* const>{},
      .foliageScatter = bindings.foliageScatter,
      .filmicOutput = prepared.filmicOutput ? &*prepared.filmicOutput : nullptr,
      .forwardProbeWorldGi = forwardProbeWorldGi ? &*forwardProbeWorldGi : nullptr,
      .forwardProbeGiPipelines =
          forwardProbeWorldGi ? std::span<rhi::Pipeline* const>(view.forwardProbeGiDraws)
                              : std::span<rhi::Pipeline* const>{},
      .volumetricFog = prepared.volumetricFog ? &*prepared.volumetricFog : nullptr,
      .proceduralSkyPipeline = (bindings.useProceduralSky && deferredInput == nullptr) ? ensureProceduralSkyPipeline()
                                                                                       : nullptr,
  });
}

void SceneRenderPipeline::commitLiveView(SceneRenderView& view, const PreparedLiveView& prepared,
                                         bool submitSucceeded) noexcept {
  if (!submitSucceeded) {
    view.temporal.valid = false;
    view.deferredLive.ao.valid = false;
    view.deferredLive.ao.frameIndex = 0;
    view.deferredLive.gi.valid = false;
    view.deferredLive.gi.frameIndex = 0;
    view.deferredLive.probeWorld.resetScreenHistory();
    view.deferredLive.specularGi.resetHistory();
    view.volumetricFog.resetHistory();
    view.motionTracker.reset();
    return;
  }
  if (prepared.deferredActive && view.deferredLive.motion.ready()) {
    view.motionTracker.commitStaged();
  } else {
    view.motionTracker.reset();
  }
  if (prepared.deferredActive && view.deferredLive.ao.deferredFullRes && view.deferredLive.ao.halfImage) {
    auto& ao = view.deferredLive.ao;
    ao.initialized[ao.next] = true;
    if (ao.historyTarget) ao.next = 1U - ao.next;
    ++ao.frameIndex;
    ao.previousClip = cameraViewProjection(prepared.unjitteredCamera.view, prepared.unjitteredCamera.projection);
    ao.scene = prepared.sceneGeneration;
    ao.cameraIdentity = prepared.cameraIdentity;
    ao.valid = true;
  } else {
    view.deferredLive.ao.valid = false;
    view.deferredLive.ao.frameIndex = 0;
  }
  if (prepared.deferredHasProbeWorldGi && view.deferredLive.probeWorld.ready()) {
    auto& pw = view.deferredLive.probeWorld;
    if (!pw.readOnlyDebugFreeze) {
      if (pw.screenProbeEnabled) {
        pw.commitCameraHistory(cameraViewProjection(prepared.unjitteredCamera.view, prepared.unjitteredCamera.projection),
                               prepared.unjitteredCamera.view, prepared.unjitteredCamera.worldMatrix,
                               prepared.sceneGeneration, prepared.cameraIdentity);
      } else if (pw.surfelEnabled) {
        pw.lastSceneGeneration = prepared.sceneGeneration;
        pw.lastCameraIdentity = prepared.cameraIdentity;
      }
      pw.advanceFrame();
    }
  }
  if (prepared.forwardHasProbeWorldGi && view.forwardProbeWorld.ready()) {
    view.forwardProbeWorld.advanceFrame();
  }
  if (prepared.deferredHasSpecularGi && view.deferredLive.specularGi.ready()) {
    auto& sg = view.deferredLive.specularGi;
    sg.commitCameraHistory(cameraViewProjection(prepared.unjitteredCamera.view, prepared.unjitteredCamera.projection),
                           prepared.unjitteredCamera.view, prepared.unjitteredCamera.worldMatrix,
                           prepared.sceneGeneration, prepared.cameraIdentity);
    sg.advanceFrame();
  }
  if (prepared.deferredHasGi && view.deferredLive.gi.trace[0]) {
    auto& gi = view.deferredLive.gi;
    gi.initialized[gi.next] = true;
    if (gi.trace[1]) gi.next = 1U - gi.next;
    ++gi.frameIndex;
    gi.previousClip = cameraViewProjection(prepared.unjitteredCamera.view, prepared.unjitteredCamera.projection);
    gi.scene = prepared.sceneGeneration;
    gi.cameraIdentity = prepared.cameraIdentity;
    gi.valid = true;
  }
  if (prepared.volumetricFog && view.volumetricFog.ready()) {
    view.volumetricFog.commitFrame(prepared.unjitteredCamera, prepared.sceneGeneration, prepared.cameraIdentity);
  }
  if (prepared.temporal) {
    view.temporal.initialized[view.temporal.next] = true;
    view.temporal.next = 1U - view.temporal.next;
    if (view.temporal.valid) ++view.temporal.sample;
    view.temporal.previousClip =
        cameraViewProjection(prepared.unjitteredCamera.view, prepared.unjitteredCamera.projection);
    view.temporal.previousProjection = prepared.unjitteredCamera.projection;
    view.temporal.previousView = prepared.unjitteredCamera.view;
    view.temporal.previousWorld = prepared.unjitteredCamera.worldMatrix;
    view.temporal.scene = prepared.sceneGeneration;
    view.temporal.cameraIdentity = prepared.cameraIdentity;
    view.temporal.source = prepared.temporalSource;
    view.temporal.content = prepared.temporalContentDigest;
    view.temporal.diffuseGi = prepared.effectiveDiffuseGi;
    view.temporal.valid = true;
  }
}

bool SceneRenderPipeline::resetViewForSceneReload(SceneRenderView& view, bool hasLocalShadowLight,
                                                  std::optional<BloomTargets> newBloomTargets, bool wantsBloom,
                                                  bool keepDirectionalCascades) {
  if (!restoreForwardMaterials(view)) return false;
  view.deferredFallbackDepthBytes = std::max(view.deferredFallbackDepthBytes, view.deferredLive.depthBytes);
  view.deferredLive.retire();
  view.deferredBlendGiPipelines.clear();
  view.deferredBlendGiDraws.clear();
  view.forwardProbeWorld.retire();
  view.forwardProbeGiPipelines.clear();
  view.forwardProbeGiDraws.clear();
  view.forwardProbeWorldAttempted = false;
  view.volumetricFog.retire();
  view.motionTracker.reset();
  view.deferredMotionDraws.clear();
  view.deferredKey.reset();
  view.deferredLiveBytes = 0;
  view.depthOfField = {};
  view.planarResources = {};
  view.localShadowUnavailable = false;
  view.localShadowFailureLogged = false;
  view.localShadowReceivers.clear();
  view.maskShadowCasters.clear();
  view.maskShadowPipelinesByDrawItem.clear();
  view.directionalCascadeUnavailable = false;
  view.instancedMaterialPipelines.clear();
  view.instancedMainPipelinesByDrawItem.clear();
  view.instancedMaskShadowCasters.clear();
  view.instancedMaskShadowPipelinesByDrawItem.clear();
  view.skinnedMaterialPipelines.clear();
  view.skinnedMainPipelinesByDrawItem.clear();
  view.skinnedMaskShadowCasters.clear();
  view.skinnedMaskShadowPipelinesByDrawItem.clear();
  view.ambientOcclusion.retire();
  view.diffuseGi = {};
  view.diffuseGiDraws.clear();
  if (!hasLocalShadowLight) {
    view.localShadowAtlas.reset();
    if (!keepDirectionalCascades) localShadowCaster_.reset();
  }
  if (!keepDirectionalCascades) {
    view.directionalCascadeAtlas.reset();
    view.directionalCascadeTileSize = 0;
  }
  if (newBloomTargets.has_value()) {
    view.bloomTargets.reset();
    view.bloomTargets.emplace(std::move(*newBloomTargets));
  } else if (!wantsBloom) {
    view.bloomTargets.reset();
  }
  return true;
}

void SceneRenderPipeline::shutdown() noexcept {
  for (auto& pipeline : bloomPipelines_) pipeline.reset();
  filmicOutputPipelines_.clear();
  lookLutPipelines_.clear();
  shadowGradePipelines_.clear();
  outputTransformSrgbPipeline_.reset();
  outputTransformUnormPipeline_.reset();
  outputTransformSampler_.reset();
  fullscreenTriangleIndexBuffer_.reset();
  fullscreenTriangleVertexBuffer_.reset();
  shadowLightSpaceBuffer_.reset();
  localShadowCaster_.reset();
  maskShadowVertexSpirv_.clear();
  maskShadowFragmentSpirv_.clear();
  temporalResolve_.reset();
  temporalComposite_.reset();
  depthOfFieldGather_.reset();
  temporalLinear_.reset();
  diffuseGiTrace_.reset();
  diffuseGiComposition_ = {};
  diffuseGiSky_.reset();
  ambientOcclusionDepthPipeline_.reset();
  ambientOcclusionPipelines_ = {};
  shadowCastPipeline_.reset();
  instancedShadowCastPipeline_.reset();
  instancedCascadeOpaquePipeline_.reset();
  instancedShadowCastAttempted_ = false;
  instancedCascadeOpaqueAttempted_ = false;
  instancedMinimalMeshVertSpirv_.clear();
  instancedUnlitTexturedVertSpirv_.clear();
  instancedLitPbrVertSpirv_.clear();
  instancedLitPbrNormalMapVertSpirv_.clear();
  instancedShadowCastVertSpirv_.clear();
  instancedShadowCastClipVertSpirv_.clear();
  instancedShadowCastMaskVertSpirv_.clear();
  instancedVertLoadAttempted_ = {};
  skinnedShadowCastPipeline_.reset();
  skinnedCascadeOpaquePipeline_.reset();
  skinnedShadowCastAttempted_ = false;
  skinnedCascadeOpaqueAttempted_ = false;
  skinnedMinimalMeshVertSpirv_.clear();
  skinnedUnlitTexturedVertSpirv_.clear();
  skinnedLitPbrVertSpirv_.clear();
  skinnedLitPbrNormalMapVertSpirv_.clear();
  skinnedShadowCastVertSpirv_.clear();
  skinnedShadowCastClipVertSpirv_.clear();
  skinnedShadowCastMaskVertSpirv_.clear();
  skinnedVertLoadAttempted_ = {};
  shadowMapSampler_.reset();
  shadowMap_.reset();
  proceduralSkyPipeline_.reset();
  proceduralSkyAttempted_ = false;
  skyPipeline_.reset();
}

}  // namespace atlantis::renderer
