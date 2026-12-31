#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/temporal_reprojection.h>
#include <bit>
#include <atlantis/runtime/runtime_application.h>

#include <atlantis/assert.h>
#include <atlantis/asset_system/load.h>
#include <atlantis/asset_system/load_environment.h>
#include <atlantis/asset_system/load_material.h>
#include <atlantis/asset_system/load_texture.h>
#include <atlantis/asset_system/material_artifact.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/log.h>
#include <atlantis/platform/platform.h>
#include <atlantis/platform/platform_event.h>
#include <atlantis/profile.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/ui_overlay.h>
#include <atlantis/renderer/viewport_overlay.h>
#include <atlantis/runtime/error_classification.h>
#include <atlantis/runtime/material_realization.h>
#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/runtime/scene_load.h>
#include <atlantis/schema.h>
#include <atlantis/shader_system/reflection_loader.h>
#include <atlantis/shader_system/rhi_integration/vertex_input_mapping.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>
#include <atlantis/world/camera.h>
#include <atlantis/world/ecs/world_components.h>
#include <atlantis/world/renderable.h>
#include <atlantis/world/world_matrix.h>

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <limits>
#include <optional>
#include <string>
#include <type_traits>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <variant>
#include <vector>

#include "diffuse_gi_scroller.h"
#include "diffuse_gi_voxelizer.h"
#include "scene_picking.h"
#include "shader_manifest_bootstrap.h"
#include <atlantis/shader_system/shader_manifest.h>

// Plan 0013 Section D5: this file's own helpers (Vertex schema,
// loadSpirvFile(), the camera math) are duplicated -- not shared --
// from examples/minimal_renderer_demo/main.cpp and
// tests/image_regression/fixture/minimal_cube_fixture.cpp, matching
// this repository's own established "duplicated, not shared" precedent
// for this exact helper set (see minimal_cube_fixture.cpp's own
// top-of-file comment).

namespace atlantis::runtime {

namespace {

using atlantis::renderer::createMaterial;
using atlantis::renderer::DrawItem;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::DepthFormat;
using atlantis::rhi::Extent2D;
using atlantis::rhi::VertexInputLayout;
using atlantis::shader_system::loadReflectionMetadata;
using atlantis::shader_system::ReflectionMetadata;
using atlantis::shader_system::rhi_integration::MeshVertexAttributeSchema;
using atlantis::shader_system::rhi_integration::toVertexInputLayout;

// Plan 0017 Section D5/ADR-0058: gains a trailing UV0 field to match
// the mesh artifact's own new 32-byte layout. Plan 0020 Section P1/P4/
// ADR-0063: gains a further trailing normal field, matching the
// artifact's own new 44-byte layout. minimal_mesh.slang declares
// neither a UV nor a normal input, so the schema below stays unchanged
// (position@0, color@1) -- these trailing bytes are present in every
// vertex this composition root uploads but are never read by this
// pipeline.
struct Vertex {
  float position[3];
  float color[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(std::is_standard_layout_v<Vertex>);
static_assert(offsetof(Vertex, position) == atlantis::asset_system::kMeshArtifactPositionOffsetBytes);
static_assert(offsetof(Vertex, color) == atlantis::asset_system::kMeshArtifactColorOffsetBytes);
static_assert(offsetof(Vertex, uv) == atlantis::asset_system::kMeshArtifactUv0OffsetBytes);
static_assert(offsetof(Vertex, normal) == atlantis::asset_system::kMeshArtifactNormalOffsetBytes);
static_assert(offsetof(Vertex, tangent) == atlantis::asset_system::kMeshArtifactTangentOffsetBytes);
static_assert(sizeof(Vertex) == atlantis::asset_system::kMeshArtifactVertexStrideBytes);

// Plan 0015 Section D10 step (g) / final review round (2026-08-24):
// the two-step publish in initializeSteps() below (scene_.emplace(),
// then meshResourceMap_'s own move-assignment) is genuinely atomic in
// effect, not merely "unlikely to fail" -- both operations are
// unconditionally noexcept, locked down here as a compile-time-
// enforced invariant rather than argued in prose or guarded with a
// catch/rollback. BakedScene's move constructor is noexcept (Plan 0051
// P4: ecs::World's is, by its own declaration); std::unordered_map<AssetId, Mesh>'s own
// move-assignment operator is noexcept per the standard's own
// [unord.map] clause whenever its Allocator/Hash/KeyEqual satisfy that
// clause's own noexcept condition, which the default
// std::allocator/std::hash<AssetId>/std::equal_to<AssetId> this map
// instantiates with all do. Given both hold, the first publish step
// cannot throw if it runs at all; and since scene_ starts
// std::nullopt and is written exactly once over RuntimeApplication's
// own lifetime (initializeSteps() runs once, from createRuntimeApplication()),
// there is no prior engaged state for emplace() to destroy first
// either. There is therefore no reachable state where scene_ is
// populated but meshResourceMap_ is not, or vice versa -- if either of
// these static_asserts were ever to start failing (e.g. a future
// change to Mesh's own type altering Hash/KeyEqual), that would be a
// compile error here, not a latent runtime risk discovered later.
// Plan 0051 P4 / Plan 0052 P9: the published scene is the bake output
// (Spec 0051), held by unique_ptr for a stable address, and its operation
// boundary (Spec 0052) -- both built before the publish, which then only
// moves them.
static_assert(std::is_nothrow_move_assignable_v<std::unique_ptr<atlantis::world::BakedScene>>,
              "scene_ = std::move(bakedScene) in initializeSteps() must be noexcept for the scene-load publish step "
              "to be genuinely atomic");
// Plan 0054 P8 (J1): the endpoint slot keeps RuntimeApplication's defaulted
// move constructor noexcept.
static_assert(std::is_nothrow_move_constructible_v<RuntimeApplication>);
static_assert(std::is_nothrow_move_constructible_v<atlantis::world::access::RuntimeWorldAccess>,
              "worldAccess_.emplace(std::move(access)) in initializeSteps() must be noexcept for the scene-load "
              "publish step to be genuinely atomic");
static_assert(
    std::is_nothrow_move_assignable_v<decltype(std::declval<SceneLoadOutcome>().meshResourceMap)>,
    "meshResourceMap_ = std::move(outcome.meshResourceMap) in initializeSteps() requires this move-assignment to "
    "be noexcept for the scene-load publish step to be genuinely atomic");
// Plan 0018 Section P11: two more instantiations of the exact same
// argument -- std::unordered_map<AssetId, T>'s own move-assignment is
// noexcept under the default allocator/hash/equality regardless of T,
// so widening the publish from two moves to four needs no new argument,
// only these two additional static_asserts (Verification Checklist V23).
static_assert(
    std::is_nothrow_move_assignable_v<decltype(std::declval<SceneLoadOutcome>().materialDataMap)>,
    "materialDataMap_ = std::move(outcome.materialDataMap) in initializeSteps() requires this move-assignment to "
    "be noexcept for the scene-load publish step to be genuinely atomic");
static_assert(
    std::is_nothrow_move_assignable_v<decltype(std::declval<SceneLoadOutcome>().textureDataMap)>,
    "textureDataMap_ = std::move(outcome.textureDataMap) in initializeSteps() requires this move-assignment to "
    "be noexcept for the scene-load publish step to be genuinely atomic");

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

[[nodiscard]] std::optional<VertexInputLayout> minimalMeshVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
      MeshVertexAttributeSchema{.location = 1, .offsetBytes = offsetof(Vertex, color)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0018 Section P10/P12: the MaterialKind::UnlitTextured shader
// pair's own vertex schema -- reads the SAME Vertex struct/mesh stride
// every mesh in this codebase's own asset pipeline already uses (the
// mesh artifact's own real, current 44-byte position+color+UV0+normal
// layout -- Plan 0020 Section P1/P4/ADR-0063, widened from Spec 0017's
// original 32-byte position+color+UV0 layout -- is a property of the
// MESH artifact, not of which material a given DrawItem happens to
// bind), mapping position@0 and uv@1 into textured_quad.slang's own two
// vertex-input locations -- color (bytes 12-23) and normal (bytes
// 32-43) are both deliberately left unread, mirroring
// textured_quad_fixture.cpp's own already-proven, identical schema
// exactly.
[[nodiscard]] std::optional<VertexInputLayout> unlitTexturedVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
      MeshVertexAttributeSchema{.location = 1, .offsetBytes = offsetof(Vertex, uv)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0019 Section P15: the MaterialKind::LitTextured shader pair's own
// vertex schema -- position@0, uv@1, and (unlike unlitTexturedVertexLayout()
// above) normal@2, cross-checked against lit_textured.slang's own
// VertexInput location by toVertexInputLayout()'s own existing
// reflection-matching (a location/offset typo fails at Implementation
// time with Result::Err(MappingError::LocationNotFoundInSchema), not
// silently at runtime).
[[nodiscard]] std::optional<VertexInputLayout> litTexturedVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
      MeshVertexAttributeSchema{.location = 1, .offsetBytes = offsetof(Vertex, uv)},
      MeshVertexAttributeSchema{.location = 2, .offsetBytes = offsetof(Vertex, normal)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0023 Milestone 4/5: the MaterialKind::PbrDirectLit shader pair's
// own vertex schema -- byte-identical to litTexturedVertexLayout()'s
// own schema above (position@0/uv@1/normal@2, matching
// pbr_direct_lit.slang's own VertexInput exactly), kept as its own,
// separately-named function rather than reusing litTexturedVertexLayout()
// directly -- matching this file's own established one-function-per-
// shader-pair convention, and cross-checked against pbr_direct_lit's
// own real reflection metadata, not lit_textured's.
[[nodiscard]] std::optional<VertexInputLayout> pbrDirectLitVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
      MeshVertexAttributeSchema{.location = 1, .offsetBytes = offsetof(Vertex, uv)},
      MeshVertexAttributeSchema{.location = 2, .offsetBytes = offsetof(Vertex, normal)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0029 Section P13: the two normal-map PBR shader pairs' own
// vertex schema -- pbrDirectLitVertexLayout()'s own schema above plus a
// trailing tangent@3, matching pbr_direct_lit_normal_map.slang/
// pbr_ibl_normal_map.slang's own VertexInput exactly (both shaders
// declare an identical vertex stage, Milestone 3) -- reused for both,
// called twice, once per variant's own real reflection metadata,
// cross-validated independently each time, mirroring
// outputTransformVertexLayout()'s own reuse pattern below.
[[nodiscard]] std::optional<VertexInputLayout> pbrNormalMapVertexLayout(const ReflectionMetadata& vertexMetadata) {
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

// Plan 0027 Milestone 8 (ADR-0072 D-3): shadow_cast.slang's own real,
// position-only VertexInput -- against the same shared 44-byte Vertex
// struct above (real asset-mesh stride), not outputTransformVertexLayout()'s
// own smaller fullscreen-triangle schema (sky's own reused geometry,
// unrelated to shadow_cast).
[[nodiscard]] std::optional<VertexInputLayout> shadowCastVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0024 Milestone 4/6: the output-transform pass's own vertex
// schema -- NOT sourced from the mesh Vertex struct above at all (this
// is the fixed, never-scene-content fullscreen triangle, Milestone 4),
// exactly one Float2 clip-space position at location 0, offset 0,
// stride 8 bytes. Both output-transform shader variants (unorm/srgb)
// declare an identical vertex stage (Milestone 4), so this one
// function is reused for both -- called twice, once per variant's own
// real reflection metadata, cross-validated independently each time.
[[nodiscard]] std::optional<VertexInputLayout> outputTransformVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = 0},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(float) * 2);
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0034 Milestone 6 (human-directed, disclosed deviation -- see this
// change's own commit message): a diagnostic-only mapping, private to
// this file, not a new Atlantis::VulkanBackend public API. Added
// because a real on-device failure (createDevice() erroring with no
// further detail logged) was otherwise undiagnosable: Atlantis::VulkanBackend
// has no existing toString()-style helper for this enum to reuse.
// Covers only the error-logging call site below; the success path is
// unchanged.
[[nodiscard]] const char* deviceCreateErrorMessage(atlantis::vulkan_backend::DeviceCreateError error) {
  switch (error) {
    case atlantis::vulkan_backend::DeviceCreateError::InstanceCreationFailed:
      return "InstanceCreationFailed";
    case atlantis::vulkan_backend::DeviceCreateError::ValidationLayerUnavailable:
      return "ValidationLayerUnavailable";
    case atlantis::vulkan_backend::DeviceCreateError::NoSuitablePhysicalDevice:
      return "NoSuitablePhysicalDevice";
    case atlantis::vulkan_backend::DeviceCreateError::DeviceCreationFailed:
      return "DeviceCreationFailed";
    case atlantis::vulkan_backend::DeviceCreateError::DynamicRenderingUnavailable:
      return "DynamicRenderingUnavailable";
  }
  return "unknown DeviceCreateError";
}

std::optional<renderer::ShaderPairBlob> loadFullscreenShaderPair(const std::string& vertexSpirvPath,
    const std::string& vertexReflectionPath, const std::string& fragmentSpirvPath) {
  auto vertexSpirv = loadSpirvFile(vertexSpirvPath);
  auto fragmentSpirv = loadSpirvFile(fragmentSpirvPath);
  auto vertexReflection = loadReflectionMetadata(vertexReflectionPath);
  if (!vertexSpirv.has_value() || !fragmentSpirv.has_value() || vertexReflection.isErr()) return std::nullopt;
  auto layout = outputTransformVertexLayout(vertexReflection.value());
  if (!layout.has_value()) return std::nullopt;
  return renderer::ShaderPairBlob{std::move(*layout), std::move(*vertexSpirv), std::move(*fragmentSpirv)};
}

[[nodiscard]] RuntimeInitError mapPipelineCreateError(renderer::SceneRenderPipelineError error) noexcept {
  switch (error) {
    case renderer::SceneRenderPipelineError::FullscreenVertexBufferFailed:
      return RuntimeInitError::FullscreenTriangleVertexBufferCreateFailed;
    case renderer::SceneRenderPipelineError::FullscreenIndexBufferFailed:
      return RuntimeInitError::FullscreenTriangleIndexBufferCreateFailed;
    case renderer::SceneRenderPipelineError::OutputTransformSamplerFailed:
      return RuntimeInitError::OutputTransformSamplerCreateFailed;
    case renderer::SceneRenderPipelineError::SkyPipelineFailed:
      return RuntimeInitError::SkyPipelineCreateFailed;
    case renderer::SceneRenderPipelineError::ShadowMapFailed:
      return RuntimeInitError::ShadowMapCreateFailed;
    case renderer::SceneRenderPipelineError::ShadowSamplerFailed:
      return RuntimeInitError::ShadowSamplerCreateFailed;
    case renderer::SceneRenderPipelineError::ShadowCastPipelineFailed:
      return RuntimeInitError::ShadowCastPipelineCreateFailed;
    case renderer::SceneRenderPipelineError::ShadowLightSpaceBufferFailed:
      return RuntimeInitError::ShadowLightSpaceBufferCreateFailed;
    case renderer::SceneRenderPipelineError::BloomPipelineFailed:
      return RuntimeInitError::BloomPipelineCreateFailed;
  }
  return RuntimeInitError::DeviceCreateFailed;
}

}  // namespace

std::optional<RuntimeApplication::RenderLookBloomPipelines>
RuntimeApplication::createRenderLookBloomPipelines(const BootstrapConfig& config) {
  if (!renderPipeline_) return std::nullopt;
  const auto& shaders = renderPipeline_->shaders();
  if (shaders.bloomDownsample && shaders.bloomUpsample && shaders.bloomComposite) {
    return renderPipeline_->createBloomPipelinesFromBlobs(*shaders.bloomDownsample, *shaders.bloomUpsample,
                                                          *shaders.bloomComposite, true);
  }
  BootstrapConfig resolved = config;
  if (!detail::resolveBootstrapPathsFromManifest(resolved)) return std::nullopt;
  const auto down = loadFullscreenShaderPair(resolved.bloomDownsampleVertexShaderSpirvPath,
      resolved.bloomDownsampleVertexShaderReflectionPath, resolved.bloomDownsampleFragmentShaderSpirvPath);
  const auto up = loadFullscreenShaderPair(resolved.bloomUpsampleVertexShaderSpirvPath,
      resolved.bloomUpsampleVertexShaderReflectionPath, resolved.bloomUpsampleFragmentShaderSpirvPath);
  const auto composite = loadFullscreenShaderPair(resolved.bloomCompositeVertexShaderSpirvPath,
      resolved.bloomCompositeVertexShaderReflectionPath, resolved.bloomCompositeFragmentShaderSpirvPath);
  if (!down || !up || !composite) return std::nullopt;
  return renderPipeline_->createBloomPipelinesFromBlobs(*down, *up, *composite, true);
}

RuntimeApplication::RuntimeApplication(PlatformSession&& session) noexcept
    : platformSession_(std::move(session)) {}

RuntimeApplication::~RuntimeApplication() { shutdown(); }

atlantis::Result<std::monostate, RuntimeInitError> RuntimeApplication::initializeSteps(
    const BootstrapConfig& launch) {
  using InitResult = Result<std::monostate, RuntimeInitError>;
  BootstrapConfig config = launch;
  renderPathRequest_ = config.renderPath;
  giQualityTier_ = config.giQualityTier;
  if (giQualityTier_.has_value()) {
    const auto profile = renderer::giQualityProfile(*giQualityTier_);
    config.diffuseGiMode = profile.diffuseMode;
    config.specularGiMode = profile.specularMode;
  }
  diffuseGiMode_ = config.diffuseGiMode;
  specularGiMode_ = config.specularGiMode;
  giDebugView_ = config.giDebugView;
  renderer::RenderPipelineShaderSet shaderSet{};
  shaderSet.cameraUniformBufferBytes = kCameraUniformBufferSizeBytes;
  bool includeDeferred = false;
#ifdef ATLANTIS_DEFERRED_FRAME
  if (renderPathRequest_ == RenderPath::Deferred) {
    shaderSet.deferredShaderDirectory = config.deferredShaderDirectory;
    includeDeferred =
        config.deferredShaderDirectory.empty() || std::filesystem::exists(config.deferredShaderDirectory);
  }
#endif
#ifdef ATLANTIS_OPAQUE_PROBE
  probeDeferred_ = config.probeDeferred;
  probeShaderDirectory_ = config.probeShaderDirectory;
  if (probeDeferred_ && !loadOpaqueProbeWriters()) {
    return InitResult::Err(RuntimeInitError::ShaderLoadFailed);
  }
#endif
  // Step 1 (Platform session) already ran in createRuntimeApplication(),
  // before this object existed -- platformSession_ was move-constructed
  // from it directly, never assigned into after the fact (PlatformSession's
  // move-assignment operator is deleted; see platform_session.h).

  if (validateEnvironmentBootstrapConfig(config).isErr()) {
    ATLANTIS_LOG_ERROR("Invalid optional environment bootstrap configuration");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::EnvironmentConfigInvalid);
  }
  // Plan 0044 P9 (ruling O2): the bloom shader paths are all set or none.
  if (validateBloomBootstrapConfig(config).isErr()) {
    ATLANTIS_LOG_ERROR("Invalid bloom bootstrap configuration: set all twelve bloom shader paths or none");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::BloomConfigInvalid);
  }
  // Plan 0027 Milestone 8 (ADR-0072 D-1/P1): unconditionally checked,
  // unlike validateEnvironmentBootstrapConfig() above -- shadow
  // infrastructure has no environment dependency.
  auto shadowConfigResult = validateShadowBootstrapConfig(config);
  if (shadowConfigResult.isErr()) {
    ATLANTIS_LOG_ERROR("Invalid shadow-casting shader bootstrap configuration");
    lifecycle_.markFailed();
    return shadowConfigResult;
  }

  sceneEnvironmentCatalog_ = config.assetCatalogSnapshot;
  if (!sceneEnvironmentCatalog_) {
    auto catalog = asset_system::loadAssetCatalog(config.assetCatalogPath);
    if (catalog.isErr()) {
      ATLANTIS_LOG_ERROR("loadAssetCatalog() failed: {}", asset_system::toString(catalog.error()));
      lifecycle_.markFailed();
      return InitResult::Err(RuntimeInitError::AssetCatalogLoadFailed);
    }
    sceneEnvironmentCatalog_ = std::make_shared<const asset_system::AssetCatalog>(std::move(catalog.value()));
  }
  auto decodedScene = decodeCatalogScene(*sceneEnvironmentCatalog_, config.sceneAsset);
  if (decodedScene.isErr()) {
    lifecycle_.markFailed();
    return InitResult::Err(decodedScene.error());
  }
  if (!launch.environmentArtifactPath.empty())
    startupEnvironment_ = SceneEnvironmentSource{{}, launch.environmentArtifactPath, launch.environmentMetadataPath};
  blackSkyBackground_ = decodedScene.value().blackSkyBackground();
  const auto selected = decodedScene.value().environment();
  activeEnvironment_ = selected ? selectSceneEnvironment(*sceneEnvironmentCatalog_, *selected) : startupEnvironment_;
  if (selected && !activeEnvironment_) {
    ATLANTIS_LOG_ERROR("scene environment {} is missing or has an unsupported catalog record", asset_system::toString(*selected));
    lifecycle_.markFailed();
    return InitResult::Err(RuntimeInitError::EnvironmentLoadFailed);
  }
  if (activeEnvironment_) {
    config.environmentArtifactPath = activeEnvironment_->artifact;
    config.environmentMetadataPath = activeEnvironment_->metadata;
  }
  const bool hasEnvironment = activeEnvironment_.has_value();
  if (validateEnvironmentBootstrapConfig(config).isErr()) {
    ATLANTIS_LOG_ERROR("Invalid environment shader configuration for the selected scene");
    lifecycle_.markFailed();
    return InitResult::Err(RuntimeInitError::EnvironmentConfigInvalid);
  }

  // Step 2: shader load (SPIR-V + reflection JSON) and VertexInputLayout resolution.
  if (!detail::resolveBootstrapPathsFromManifest(config)) {
    lifecycle_.markFailed();
    return InitResult::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto vertexSpirvOpt = loadSpirvFile(config.vertexShaderSpirvPath);
  auto fragmentSpirvOpt = loadSpirvFile(config.fragmentShaderSpirvPath);
  if (!vertexSpirvOpt.has_value() || !fragmentSpirvOpt.has_value()) {
    ATLANTIS_LOG_ERROR("Failed to load shader SPIR-V from {} / {}", config.vertexShaderSpirvPath,
                        config.fragmentShaderSpirvPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto vertexReflectionResult = loadReflectionMetadata(config.vertexShaderReflectionPath);
  if (vertexReflectionResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadReflectionMetadata() failed for {}", config.vertexShaderReflectionPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto layoutOpt = minimalMeshVertexLayout(vertexReflectionResult.value());
  if (!layoutOpt.has_value()) {
    ATLANTIS_LOG_ERROR("minimalMeshVertexLayout(): reflected vertex-input attributes do not match the Vertex schema");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  shaderSet.minimalMesh = {std::move(layoutOpt.value()), std::move(vertexSpirvOpt.value()),
                           std::move(fragmentSpirvOpt.value())};

  // Step 2b (Plan 0018 Section P10): the second, MaterialKind::UnlitTextured
  // built-in shader pair -- same shape as step 2 above, mirrored exactly.
  auto unlitTexturedVertexSpirvOpt = loadSpirvFile(config.unlitTexturedVertexShaderSpirvPath);
  auto unlitTexturedFragmentSpirvOpt = loadSpirvFile(config.unlitTexturedFragmentShaderSpirvPath);
  if (!unlitTexturedVertexSpirvOpt.has_value() || !unlitTexturedFragmentSpirvOpt.has_value()) {
    ATLANTIS_LOG_ERROR("Failed to load shader SPIR-V from {} / {}", config.unlitTexturedVertexShaderSpirvPath,
                        config.unlitTexturedFragmentShaderSpirvPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto unlitTexturedVertexReflectionResult = loadReflectionMetadata(config.unlitTexturedVertexShaderReflectionPath);
  if (unlitTexturedVertexReflectionResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadReflectionMetadata() failed for {}", config.unlitTexturedVertexShaderReflectionPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto unlitTexturedLayoutOpt = unlitTexturedVertexLayout(unlitTexturedVertexReflectionResult.value());
  if (!unlitTexturedLayoutOpt.has_value()) {
    ATLANTIS_LOG_ERROR(
        "unlitTexturedVertexLayout(): reflected vertex-input attributes do not match the Vertex schema");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  shaderSet.unlitTextured = {std::move(unlitTexturedLayoutOpt.value()), std::move(unlitTexturedVertexSpirvOpt.value()),
                             std::move(unlitTexturedFragmentSpirvOpt.value())};

  // Step 2c (Plan 0019 Section P6/P11): the third, MaterialKind::LitTextured
  // built-in shader pair -- same shape as step 2b above, mirrored exactly.
  auto litTexturedVertexSpirvOpt = loadSpirvFile(config.litTexturedVertexShaderSpirvPath);
  auto litTexturedFragmentSpirvOpt = loadSpirvFile(config.litTexturedFragmentShaderSpirvPath);
  if (!litTexturedVertexSpirvOpt.has_value() || !litTexturedFragmentSpirvOpt.has_value()) {
    ATLANTIS_LOG_ERROR("Failed to load shader SPIR-V from {} / {}", config.litTexturedVertexShaderSpirvPath,
                        config.litTexturedFragmentShaderSpirvPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto litTexturedVertexReflectionResult = loadReflectionMetadata(config.litTexturedVertexShaderReflectionPath);
  if (litTexturedVertexReflectionResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadReflectionMetadata() failed for {}", config.litTexturedVertexShaderReflectionPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto litTexturedLayoutOpt = litTexturedVertexLayout(litTexturedVertexReflectionResult.value());
  if (!litTexturedLayoutOpt.has_value()) {
    ATLANTIS_LOG_ERROR("litTexturedVertexLayout(): reflected vertex-input attributes do not match the Vertex schema");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  shaderSet.litTextured = {std::move(litTexturedLayoutOpt.value()), std::move(litTexturedVertexSpirvOpt.value()),
                           std::move(litTexturedFragmentSpirvOpt.value())};

  // Step 2d (Plan 0023 Milestone 5): the fourth, MaterialKind::PbrDirectLit
  // built-in shader pair -- same shape as step 2c above, mirrored exactly.
  auto pbrDirectLitVertexSpirvOpt = loadSpirvFile(config.pbrDirectLitVertexShaderSpirvPath);
  auto pbrDirectLitFragmentSpirvOpt = loadSpirvFile(config.pbrDirectLitFragmentShaderSpirvPath);
  if (!pbrDirectLitVertexSpirvOpt.has_value() || !pbrDirectLitFragmentSpirvOpt.has_value()) {
    ATLANTIS_LOG_ERROR("Failed to load shader SPIR-V from {} / {}", config.pbrDirectLitVertexShaderSpirvPath,
                        config.pbrDirectLitFragmentShaderSpirvPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto pbrDirectLitVertexReflectionResult = loadReflectionMetadata(config.pbrDirectLitVertexShaderReflectionPath);
  if (pbrDirectLitVertexReflectionResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadReflectionMetadata() failed for {}", config.pbrDirectLitVertexShaderReflectionPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto pbrDirectLitLayoutOpt = pbrDirectLitVertexLayout(pbrDirectLitVertexReflectionResult.value());
  if (!pbrDirectLitLayoutOpt.has_value()) {
    ATLANTIS_LOG_ERROR(
        "pbrDirectLitVertexLayout(): reflected vertex-input attributes do not match the Vertex schema");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  shaderSet.pbrDirectLit = {std::move(pbrDirectLitLayoutOpt.value()), std::move(pbrDirectLitVertexSpirvOpt.value()),
                            std::move(pbrDirectLitFragmentSpirvOpt.value())};

  // Step 2d-2 (Plan 0029 Section P15): the fifth, normal-map
  // MaterialKind::PbrDirectLit built-in shader pair -- unconditionally
  // required, same shape as step 2d above, mirrored exactly, except its
  // own vertex layout is resolved via pbrNormalMapVertexLayout() (the
  // tangent-carrying schema).
  auto pbrDirectLitNormalMapVertexSpirvOpt = loadSpirvFile(config.pbrDirectLitNormalMapVertexShaderSpirvPath);
  auto pbrDirectLitNormalMapFragmentSpirvOpt = loadSpirvFile(config.pbrDirectLitNormalMapFragmentShaderSpirvPath);
  if (!pbrDirectLitNormalMapVertexSpirvOpt.has_value() || !pbrDirectLitNormalMapFragmentSpirvOpt.has_value()) {
    ATLANTIS_LOG_ERROR("Failed to load shader SPIR-V from {} / {}", config.pbrDirectLitNormalMapVertexShaderSpirvPath,
                        config.pbrDirectLitNormalMapFragmentShaderSpirvPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto pbrDirectLitNormalMapVertexReflectionResult =
      loadReflectionMetadata(config.pbrDirectLitNormalMapVertexShaderReflectionPath);
  if (pbrDirectLitNormalMapVertexReflectionResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadReflectionMetadata() failed for {}",
                        config.pbrDirectLitNormalMapVertexShaderReflectionPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto pbrDirectLitNormalMapLayoutOpt = pbrNormalMapVertexLayout(pbrDirectLitNormalMapVertexReflectionResult.value());
  if (!pbrDirectLitNormalMapLayoutOpt.has_value()) {
    ATLANTIS_LOG_ERROR(
        "pbrNormalMapVertexLayout(): reflected vertex-input attributes do not match the Vertex schema");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  shaderSet.pbrDirectLitNormalMap = {std::move(pbrDirectLitNormalMapLayoutOpt.value()),
                                     std::move(pbrDirectLitNormalMapVertexSpirvOpt.value()),
                                     std::move(pbrDirectLitNormalMapFragmentSpirvOpt.value())};

  for (const auto& [path, target] : {
           std::pair{&config.pbrIblOcclusionFragmentShaderSpirvPath, &shaderSet.occlusionFragmentSpirv},
           std::pair{&config.pbrIblOcclusionPackedFragmentShaderSpirvPath, &shaderSet.occlusionPackedFragmentSpirv},
           std::pair{&config.pbrIblOcclusionNormalFragmentShaderSpirvPath, &shaderSet.occlusionNormalFragmentSpirv},
           std::pair{&config.pbrIblOcclusionNormalPackedFragmentShaderSpirvPath, &shaderSet.occlusionNormalPackedFragmentSpirv},
           std::pair{&config.pbrDirectLitMetallicRoughnessFragmentShaderSpirvPath, &shaderSet.packedFragmentSpirv},
           std::pair{&config.pbrDirectLitNormalMapMetallicRoughnessFragmentShaderSpirvPath, &shaderSet.packedNormalFragmentSpirv}}) {
    if (path->empty()) continue;
    auto words = loadSpirvFile(*path);
    if (!words) {
      ATLANTIS_LOG_ERROR("Failed to load mapped material shader SPIR-V from {}", *path);
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
    }
    *target = std::move(*words);
  }

  // Step 2e (Plan 0025/M7): the IBL PBR pair is loaded only when an
  // environment is configured; no-environment bootstrap never validates or
  // retains it and therefore preserves the old PBR path structurally.
  if (hasEnvironment) {
    auto pbrIblVertexSpirvOpt = loadSpirvFile(config.pbrIblVertexShaderSpirvPath);
    auto pbrIblFragmentSpirvOpt = loadSpirvFile(config.pbrIblFragmentShaderSpirvPath);
    auto pbrIblVertexReflectionResult = loadReflectionMetadata(config.pbrIblVertexShaderReflectionPath);
    if (!pbrIblVertexSpirvOpt.has_value() || !pbrIblFragmentSpirvOpt.has_value() ||
        pbrIblVertexReflectionResult.isErr()) {
      ATLANTIS_LOG_ERROR("Failed to load the configured pbrIbl shader pair");
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
    }
    auto pbrIblLayoutOpt = pbrDirectLitVertexLayout(pbrIblVertexReflectionResult.value());
    if (!pbrIblLayoutOpt.has_value()) {
      ATLANTIS_LOG_ERROR("pbrIbl reflected vertex inputs do not match the PBR Vertex schema");
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
    }
    shaderSet.pbrIbl = {std::move(pbrIblLayoutOpt.value()), std::move(pbrIblVertexSpirvOpt.value()),
                        std::move(pbrIblFragmentSpirvOpt.value())};

    // Plan 0029 Section P15: the normal-map IBL PBR pair -- same
    // hasEnvironment gate, same shape as the pbrIbl load immediately
    // above, except its own vertex layout is resolved via
    // pbrNormalMapVertexLayout() (the tangent-carrying schema).
    auto pbrIblNormalMapVertexSpirvOpt = loadSpirvFile(config.pbrIblNormalMapVertexShaderSpirvPath);
    auto pbrIblNormalMapFragmentSpirvOpt = loadSpirvFile(config.pbrIblNormalMapFragmentShaderSpirvPath);
    auto pbrIblNormalMapVertexReflectionResult =
        loadReflectionMetadata(config.pbrIblNormalMapVertexShaderReflectionPath);
    if (!pbrIblNormalMapVertexSpirvOpt.has_value() || !pbrIblNormalMapFragmentSpirvOpt.has_value() ||
        pbrIblNormalMapVertexReflectionResult.isErr()) {
      ATLANTIS_LOG_ERROR("Failed to load the configured pbrIblNormalMap shader pair");
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
    }
    auto pbrIblNormalMapLayoutOpt = pbrNormalMapVertexLayout(pbrIblNormalMapVertexReflectionResult.value());
    if (!pbrIblNormalMapLayoutOpt.has_value()) {
      ATLANTIS_LOG_ERROR("pbrIblNormalMap reflected vertex inputs do not match the PBR normal-map Vertex schema");
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
    }
    shaderSet.pbrIblNormalMap = {std::move(pbrIblNormalMapLayoutOpt.value()),
                                 std::move(pbrIblNormalMapVertexSpirvOpt.value()),
                                 std::move(pbrIblNormalMapFragmentSpirvOpt.value())};

    // Plan 0035 Milestone 2 (ADR-0081): PbrClearcoat's own two IBL-lit
    // shader pairs -- narrower gate than pbrIbl/pbrIblNormalMap/sky
    // above: loaded only when BOTH hasEnvironment (this block) AND
    // config.pbrClearcoatIblVertexShaderSpirvPath is itself non-empty
    // (bootstrap_config.h's own comment on why these 8 fields are
    // genuinely optional, unlike every other field group in this
    // block). A composition root that never populates these fields
    // simply never realizes a PbrClearcoat material -- selectShaderPair()
    // (material_realization.cpp) is never reached for that kind in that
    // case.
    if (!config.pbrClearcoatIblVertexShaderSpirvPath.empty()) {
      auto pbrClearcoatIblVertexSpirvOpt = loadSpirvFile(config.pbrClearcoatIblVertexShaderSpirvPath);
      auto pbrClearcoatIblFragmentSpirvOpt = loadSpirvFile(config.pbrClearcoatIblFragmentShaderSpirvPath);
      auto pbrClearcoatIblVertexReflectionResult =
          loadReflectionMetadata(config.pbrClearcoatIblVertexShaderReflectionPath);
      if (!pbrClearcoatIblVertexSpirvOpt.has_value() || !pbrClearcoatIblFragmentSpirvOpt.has_value() ||
          pbrClearcoatIblVertexReflectionResult.isErr()) {
        ATLANTIS_LOG_ERROR("Failed to load the configured pbrClearcoatIbl shader pair");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      auto pbrClearcoatIblLayoutOpt = pbrDirectLitVertexLayout(pbrClearcoatIblVertexReflectionResult.value());
      if (!pbrClearcoatIblLayoutOpt.has_value()) {
        ATLANTIS_LOG_ERROR("pbrClearcoatIbl reflected vertex inputs do not match the PBR Vertex schema");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      shaderSet.pbrClearcoatIbl = {std::move(pbrClearcoatIblLayoutOpt.value()),
                                   std::move(pbrClearcoatIblVertexSpirvOpt.value()),
                                   std::move(pbrClearcoatIblFragmentSpirvOpt.value())};

      auto pbrClearcoatIblNormalMapVertexSpirvOpt =
          loadSpirvFile(config.pbrClearcoatIblNormalMapVertexShaderSpirvPath);
      auto pbrClearcoatIblNormalMapFragmentSpirvOpt =
          loadSpirvFile(config.pbrClearcoatIblNormalMapFragmentShaderSpirvPath);
      auto pbrClearcoatIblNormalMapVertexReflectionResult =
          loadReflectionMetadata(config.pbrClearcoatIblNormalMapVertexShaderReflectionPath);
      if (!pbrClearcoatIblNormalMapVertexSpirvOpt.has_value() ||
          !pbrClearcoatIblNormalMapFragmentSpirvOpt.has_value() ||
          pbrClearcoatIblNormalMapVertexReflectionResult.isErr()) {
        ATLANTIS_LOG_ERROR("Failed to load the configured pbrClearcoatIblNormalMap shader pair");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      auto pbrClearcoatIblNormalMapLayoutOpt =
          pbrNormalMapVertexLayout(pbrClearcoatIblNormalMapVertexReflectionResult.value());
      if (!pbrClearcoatIblNormalMapLayoutOpt.has_value()) {
        ATLANTIS_LOG_ERROR(
            "pbrClearcoatIblNormalMap reflected vertex inputs do not match the PBR normal-map Vertex schema");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      shaderSet.pbrClearcoatIblNormalMap = {std::move(pbrClearcoatIblNormalMapLayoutOpt.value()),
                                            std::move(pbrClearcoatIblNormalMapVertexSpirvOpt.value()),
                                            std::move(pbrClearcoatIblNormalMapFragmentSpirvOpt.value())};
    }

    // Plan 0035 Milestone 3 (ADR-0081): PbrSheen's own two IBL-lit
    // shader pairs -- identical gating shape to PbrClearcoat's own pair
    // immediately above (BOTH hasEnvironment AND
    // config.pbrSheenIblVertexShaderSpirvPath non-empty).
    if (!config.pbrSheenIblVertexShaderSpirvPath.empty()) {
      auto pbrSheenIblVertexSpirvOpt = loadSpirvFile(config.pbrSheenIblVertexShaderSpirvPath);
      auto pbrSheenIblFragmentSpirvOpt = loadSpirvFile(config.pbrSheenIblFragmentShaderSpirvPath);
      auto pbrSheenIblVertexReflectionResult = loadReflectionMetadata(config.pbrSheenIblVertexShaderReflectionPath);
      if (!pbrSheenIblVertexSpirvOpt.has_value() || !pbrSheenIblFragmentSpirvOpt.has_value() ||
          pbrSheenIblVertexReflectionResult.isErr()) {
        ATLANTIS_LOG_ERROR("Failed to load the configured pbrSheenIbl shader pair");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      auto pbrSheenIblLayoutOpt = pbrDirectLitVertexLayout(pbrSheenIblVertexReflectionResult.value());
      if (!pbrSheenIblLayoutOpt.has_value()) {
        ATLANTIS_LOG_ERROR("pbrSheenIbl reflected vertex inputs do not match the PBR Vertex schema");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      shaderSet.pbrSheenIbl = {std::move(pbrSheenIblLayoutOpt.value()), std::move(pbrSheenIblVertexSpirvOpt.value()),
                               std::move(pbrSheenIblFragmentSpirvOpt.value())};

      auto pbrSheenIblNormalMapVertexSpirvOpt = loadSpirvFile(config.pbrSheenIblNormalMapVertexShaderSpirvPath);
      auto pbrSheenIblNormalMapFragmentSpirvOpt = loadSpirvFile(config.pbrSheenIblNormalMapFragmentShaderSpirvPath);
      auto pbrSheenIblNormalMapVertexReflectionResult =
          loadReflectionMetadata(config.pbrSheenIblNormalMapVertexShaderReflectionPath);
      if (!pbrSheenIblNormalMapVertexSpirvOpt.has_value() || !pbrSheenIblNormalMapFragmentSpirvOpt.has_value() ||
          pbrSheenIblNormalMapVertexReflectionResult.isErr()) {
        ATLANTIS_LOG_ERROR("Failed to load the configured pbrSheenIblNormalMap shader pair");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      auto pbrSheenIblNormalMapLayoutOpt =
          pbrNormalMapVertexLayout(pbrSheenIblNormalMapVertexReflectionResult.value());
      if (!pbrSheenIblNormalMapLayoutOpt.has_value()) {
        ATLANTIS_LOG_ERROR(
            "pbrSheenIblNormalMap reflected vertex inputs do not match the PBR normal-map Vertex schema");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      shaderSet.pbrSheenIblNormalMap = {std::move(pbrSheenIblNormalMapLayoutOpt.value()),
                                        std::move(pbrSheenIblNormalMapVertexSpirvOpt.value()),
                                        std::move(pbrSheenIblNormalMapFragmentSpirvOpt.value())};
    }

    // Plan 0035 Milestone 4 (ADR-0081): PbrAnisotropic's own two IBL-lit
    // shader pairs -- identical gating shape to PbrClearcoat/PbrSheen's
    // own pairs immediately above (BOTH hasEnvironment AND
    // config.pbrAnisotropicIblVertexShaderSpirvPath non-empty). UNLIKE
    // every PBR pair above (including the non-normal-map PbrClearcoat/
    // PbrSheen trios, resolved via pbrDirectLitVertexLayout()), BOTH
    // variants here are resolved via pbrNormalMapVertexLayout() -- this
    // Milestone's own fragment-stage tangent rotation needs the tangent
    // vertex attribute even when no normal map texture is bound (Spec
    // 0035's own Milestone 4 shape), so pbrAnisotropicIbl.slang itself
    // declares the same 4-attribute vertex input as
    // pbrAnisotropicIblNormalMap.slang, not the 3-attribute schema its
    // non-normal-map siblings use.
    if (!config.pbrAnisotropicIblVertexShaderSpirvPath.empty()) {
      auto pbrAnisotropicIblVertexSpirvOpt = loadSpirvFile(config.pbrAnisotropicIblVertexShaderSpirvPath);
      auto pbrAnisotropicIblFragmentSpirvOpt = loadSpirvFile(config.pbrAnisotropicIblFragmentShaderSpirvPath);
      auto pbrAnisotropicIblVertexReflectionResult =
          loadReflectionMetadata(config.pbrAnisotropicIblVertexShaderReflectionPath);
      if (!pbrAnisotropicIblVertexSpirvOpt.has_value() || !pbrAnisotropicIblFragmentSpirvOpt.has_value() ||
          pbrAnisotropicIblVertexReflectionResult.isErr()) {
        ATLANTIS_LOG_ERROR("Failed to load the configured pbrAnisotropicIbl shader pair");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      auto pbrAnisotropicIblLayoutOpt = pbrNormalMapVertexLayout(pbrAnisotropicIblVertexReflectionResult.value());
      if (!pbrAnisotropicIblLayoutOpt.has_value()) {
        ATLANTIS_LOG_ERROR("pbrAnisotropicIbl reflected vertex inputs do not match the PBR normal-map Vertex schema");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      shaderSet.pbrAnisotropicIbl = {std::move(pbrAnisotropicIblLayoutOpt.value()),
                                     std::move(pbrAnisotropicIblVertexSpirvOpt.value()),
                                     std::move(pbrAnisotropicIblFragmentSpirvOpt.value())};

      auto pbrAnisotropicIblNormalMapVertexSpirvOpt =
          loadSpirvFile(config.pbrAnisotropicIblNormalMapVertexShaderSpirvPath);
      auto pbrAnisotropicIblNormalMapFragmentSpirvOpt =
          loadSpirvFile(config.pbrAnisotropicIblNormalMapFragmentShaderSpirvPath);
      auto pbrAnisotropicIblNormalMapVertexReflectionResult =
          loadReflectionMetadata(config.pbrAnisotropicIblNormalMapVertexShaderReflectionPath);
      if (!pbrAnisotropicIblNormalMapVertexSpirvOpt.has_value() ||
          !pbrAnisotropicIblNormalMapFragmentSpirvOpt.has_value() ||
          pbrAnisotropicIblNormalMapVertexReflectionResult.isErr()) {
        ATLANTIS_LOG_ERROR("Failed to load the configured pbrAnisotropicIblNormalMap shader pair");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      auto pbrAnisotropicIblNormalMapLayoutOpt =
          pbrNormalMapVertexLayout(pbrAnisotropicIblNormalMapVertexReflectionResult.value());
      if (!pbrAnisotropicIblNormalMapLayoutOpt.has_value()) {
        ATLANTIS_LOG_ERROR(
            "pbrAnisotropicIblNormalMap reflected vertex inputs do not match the PBR normal-map Vertex schema");
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
      }
      shaderSet.pbrAnisotropicIblNormalMap = {std::move(pbrAnisotropicIblNormalMapLayoutOpt.value()),
                                              std::move(pbrAnisotropicIblNormalMapVertexSpirvOpt.value()),
                                              std::move(pbrAnisotropicIblNormalMapFragmentSpirvOpt.value())};
    }

    // Plan 0026 Milestone 3 (ADR-0071): the sky shader pair -- same
    // hasEnvironment gate, same shape as the pbrIbl load immediately
    // above. Its own vertex layout is resolved via the existing
    // outputTransformVertexLayout() (P1's reused fullscreen schema), not
    // a new vertex-layout function.
    auto skyVertexSpirvOpt = loadSpirvFile(config.skyVertexShaderSpirvPath);
    auto skyFragmentSpirvOpt = loadSpirvFile(config.skyFragmentShaderSpirvPath);
    auto skyVertexReflectionResult = loadReflectionMetadata(config.skyVertexShaderReflectionPath);
    if (!skyVertexSpirvOpt.has_value() || !skyFragmentSpirvOpt.has_value() || skyVertexReflectionResult.isErr()) {
      ATLANTIS_LOG_ERROR("Failed to load the configured sky shader pair");
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
    }
    auto skyLayoutOpt = outputTransformVertexLayout(skyVertexReflectionResult.value());
    if (!skyLayoutOpt.has_value()) {
      ATLANTIS_LOG_ERROR("sky reflected vertex inputs do not match the fullscreen-triangle schema");
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
    }
    shaderSet.sky = {std::move(skyLayoutOpt.value()), std::move(skyVertexSpirvOpt.value()),
                     std::move(skyFragmentSpirvOpt.value())};
  }

  shaderSet.shadowGradeUnormFragmentSpirvPath = config.shadowGradeUnormFragmentSpirvPath;
  shaderSet.shadowGradeSrgbFragmentSpirvPath = config.shadowGradeSrgbFragmentSpirvPath;
  auto outputTransformUnormVertexSpirvOpt = loadSpirvFile(config.outputTransformUnormVertexShaderSpirvPath);
  auto outputTransformUnormFragmentSpirvOpt = loadSpirvFile(config.outputTransformUnormFragmentShaderSpirvPath);
  if (!outputTransformUnormVertexSpirvOpt.has_value() || !outputTransformUnormFragmentSpirvOpt.has_value()) {
    ATLANTIS_LOG_ERROR("Failed to load shader SPIR-V from {} / {}", config.outputTransformUnormVertexShaderSpirvPath,
                        config.outputTransformUnormFragmentShaderSpirvPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto outputTransformUnormVertexReflectionResult =
      loadReflectionMetadata(config.outputTransformUnormVertexShaderReflectionPath);
  if (outputTransformUnormVertexReflectionResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadReflectionMetadata() failed for {}", config.outputTransformUnormVertexShaderReflectionPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto outputTransformUnormLayoutOpt = outputTransformVertexLayout(outputTransformUnormVertexReflectionResult.value());
  if (!outputTransformUnormLayoutOpt.has_value()) {
    ATLANTIS_LOG_ERROR(
        "outputTransformVertexLayout(): reflected vertex-input attributes do not match the fullscreen-triangle "
        "schema (unorm)");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  shaderSet.outputTransformUnorm = {std::move(outputTransformUnormLayoutOpt.value()),
                                    std::move(outputTransformUnormVertexSpirvOpt.value()),
                                    std::move(outputTransformUnormFragmentSpirvOpt.value())};

  auto outputTransformSrgbVertexSpirvOpt = loadSpirvFile(config.outputTransformSrgbVertexShaderSpirvPath);
  auto outputTransformSrgbFragmentSpirvOpt = loadSpirvFile(config.outputTransformSrgbFragmentShaderSpirvPath);
  if (!outputTransformSrgbVertexSpirvOpt.has_value() || !outputTransformSrgbFragmentSpirvOpt.has_value()) {
    ATLANTIS_LOG_ERROR("Failed to load shader SPIR-V from {} / {}", config.outputTransformSrgbVertexShaderSpirvPath,
                        config.outputTransformSrgbFragmentShaderSpirvPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto outputTransformSrgbVertexReflectionResult =
      loadReflectionMetadata(config.outputTransformSrgbVertexShaderReflectionPath);
  if (outputTransformSrgbVertexReflectionResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadReflectionMetadata() failed for {}", config.outputTransformSrgbVertexShaderReflectionPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto outputTransformSrgbLayoutOpt = outputTransformVertexLayout(outputTransformSrgbVertexReflectionResult.value());
  if (!outputTransformSrgbLayoutOpt.has_value()) {
    ATLANTIS_LOG_ERROR(
        "outputTransformVertexLayout(): reflected vertex-input attributes do not match the fullscreen-triangle "
        "schema (srgb)");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  shaderSet.outputTransformSrgb = {std::move(outputTransformSrgbLayoutOpt.value()),
                                   std::move(outputTransformSrgbVertexSpirvOpt.value()),
                                   std::move(outputTransformSrgbFragmentSpirvOpt.value())};

  // Step 2g (Plan 0027 Milestone 8, ADR-0072 D-1/P1): the shadow-casting
  // shader pair -- unconditional (unlike the pbrIbl/sky pair above),
  // same shape as step 2d. Not retained as a member (unlike every other
  // shader pair above): shadowCastPipeline_ is built once, immediately
  // below in this same function, and never rebuilt, so these local
  // SPIR-V/layout values need no lifetime beyond this call.
  auto shadowCastVertexSpirvOpt = loadSpirvFile(config.shadowCastVertexShaderSpirvPath);
  auto shadowCastFragmentSpirvOpt = loadSpirvFile(config.shadowCastFragmentShaderSpirvPath);
  if (!shadowCastVertexSpirvOpt.has_value() || !shadowCastFragmentSpirvOpt.has_value()) {
    ATLANTIS_LOG_ERROR("Failed to load shader SPIR-V from {} / {}", config.shadowCastVertexShaderSpirvPath,
                        config.shadowCastFragmentShaderSpirvPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto shadowCastVertexReflectionResult = loadReflectionMetadata(config.shadowCastVertexShaderReflectionPath);
  if (shadowCastVertexReflectionResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadReflectionMetadata() failed for {}", config.shadowCastVertexShaderReflectionPath);
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  auto shadowCastLayoutOpt = shadowCastVertexLayout(shadowCastVertexReflectionResult.value());
  if (!shadowCastLayoutOpt.has_value()) {
    ATLANTIS_LOG_ERROR("shadowCastVertexLayout(): reflected vertex-input attributes do not match the Vertex schema");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
  }
  meshPositionVertexLayout_ = shadowCastLayoutOpt.value();
  shaderSet.shadowCast = {std::move(shadowCastLayoutOpt.value()), std::move(shadowCastVertexSpirvOpt.value()),
                          std::move(shadowCastFragmentSpirvOpt.value())};
  shaderSet.localShadowShaderDirectory =
      std::filesystem::path(config.shadowCastVertexShaderSpirvPath).parent_path().parent_path() / "local_shadow";

  if (hasBloomShaderPaths(config)) {
    shaderSet.bloomDownsample =
        loadFullscreenShaderPair(config.bloomDownsampleVertexShaderSpirvPath,
                                 config.bloomDownsampleVertexShaderReflectionPath,
                                 config.bloomDownsampleFragmentShaderSpirvPath);
    shaderSet.bloomUpsample =
        loadFullscreenShaderPair(config.bloomUpsampleVertexShaderSpirvPath,
                                 config.bloomUpsampleVertexShaderReflectionPath,
                                 config.bloomUpsampleFragmentShaderSpirvPath);
    shaderSet.bloomComposite = loadFullscreenShaderPair(config.bloomCompositeVertexShaderSpirvPath,
                                                        config.bloomCompositeVertexShaderReflectionPath,
                                                        config.bloomCompositeFragmentShaderSpirvPath);
    if (!shaderSet.bloomDownsample || !shaderSet.bloomUpsample || !shaderSet.bloomComposite) {
      ATLANTIS_LOG_ERROR("Failed to load the configured bloom shader pairs");
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
    }
  }

  // Step 3: Device (Spec 0327 / ADR 0361 D4: omit WSI when headless).
  headlessMode_ = config.headless;
  headlessColorFormat_ = config.headlessColorFormat;
  headlessExtent_ = {config.requestedClientWidth > 0 ? config.requestedClientWidth : 1280u,
                     config.requestedClientHeight > 0 ? config.requestedClientHeight : 720u};
  auto deviceResult = atlantis::vulkan_backend::createDevice({
      .applicationName = config.applicationName,
      .enableValidationLayers = config.enableValidationLayers,
      .enablePresentation = !config.headless,
  });
  if (deviceResult.isErr()) {
    ATLANTIS_LOG_ERROR("createDevice() failed: {}", deviceCreateErrorMessage(deviceResult.error()));
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::DeviceCreateFailed);
  }
  device_ = std::move(deviceResult.value());

  if (headlessMode_) {
    auto offscreenResult = device_->createOffscreenTarget({
        .extent = headlessExtent_,
        .format = headlessColorFormat_,
        .debugName = ATL_DEBUG_NAME("headless_frame"),
    });
    if (offscreenResult.isErr()) {
      ATLANTIS_LOG_ERROR("createOffscreenTarget() (headless) failed");
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::DeviceCreateFailed);
    }
    headlessOffscreen_ = std::move(offscreenResult.value());
  }

  // Step 4: camera uniform Buffer. Plan 0019 Section P7: widened from
  // sizeof(float) * 32 (view + projection only) to also carry
  // FrameLightingData (176 bytes) appended immediately after, at
  // absolute byte offset 128 -- the one-time light-capture write (P9,
  // runFrame()) targets exactly this tail region. Plan 0023 Milestone 2
  // (ADR-0062's own Accepted Amendment): further widened with a
  // tail-only CameraWorldPositionData (16 bytes) appended after
  // FrameLightingData, at absolute byte offset 304 -- CameraMatrices
  // and FrameLightingData themselves stay byte-for-byte unmodified.
  auto cameraBufferResult =
      device_->createBuffer({.purpose = BufferPurpose::Uniform, .sizeBytes = kCameraUniformBufferSizeBytes,
       .debugName = ATL_DEBUG_NAME("camera_uniform")});
  if (cameraBufferResult.isErr()) {
    ATLANTIS_LOG_ERROR("createBuffer() (camera uniform) failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::CameraBufferCreateFailed);
  }
  cameraBuffer_ = std::move(cameraBufferResult.value());

  // Step 4b (Spec 0196 / ADR 0237): SceneRenderPipeline creates and owns the
  // shared device-level rendering pipelines (fullscreen geometry, samplers,
  // sky, directional shadow map/cast/light-space UBO, and bloom pipelines).
  auto pipelineResult = renderer::SceneRenderPipeline::create(*device_, std::move(shaderSet), hasEnvironment);
  if (pipelineResult.isErr()) {
    lifecycle_.markFailed();
    return InitResult::Err(mapPipelineCreateError(pipelineResult.error()));
  }
  renderPipeline_.emplace(std::move(pipelineResult.value()));

  const auto& minimalMeshShaders = renderPipeline_->shaders().minimalMesh;
  auto fallbackMaterialResult = createMaterial(
      *device_, {.vertexShader = {.spirvWords = minimalMeshShaders.vertexSpirv.data(),
                                  .wordCount = minimalMeshShaders.vertexSpirv.size()},
                 .fragmentShader = {.spirvWords = minimalMeshShaders.fragmentSpirv.data(),
                                    .wordCount = minimalMeshShaders.fragmentSpirv.size()},
                 .vertexInputLayout = minimalMeshShaders.layout,
                 .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
                 .depthFormat = DepthFormat::D32Sfloat,
                 .pushConstantSizeBytes = sizeof(float) * 16});
  if (fallbackMaterialResult.isErr()) {
    ATLANTIS_LOG_ERROR("createMaterial() (fallback) failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::FallbackMaterialCreateFailed);
  }
  fallbackMaterial_ = std::make_unique<atlantis::renderer::Material>(std::move(fallbackMaterialResult.value()));

  // Step 5: scene load.
  auto sceneLoadResult = loadAndBakeScene(config, device_.get(), minimalMeshShaders.layout,
                                          sceneEnvironmentCatalog_.get(), std::move(decodedScene.value()));
  if (sceneLoadResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadAndBakeScene() failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(sceneLoadResult.error());
  }
  SceneLoadOutcome& outcome = sceneLoadResult.value();

  std::optional<atlantis::asset_system::EnvironmentAssetData> loadedEnvironment;
  if (activeEnvironment_) {
    loadedEnvironment = loadSceneEnvironment(*activeEnvironment_, config.assetCatalogPath);
    if (!loadedEnvironment) {
      lifecycle_.markFailed();
      return InitResult::Err(RuntimeInitError::EnvironmentLoadFailed);
    }
    if (selected) {
      auto realized = uploadSceneEnvironment(*loadedEnvironment);
      if (realized.isErr()) {
        ATLANTIS_LOG_ERROR("scene environment {} GPU preparation failed", asset_system::toString(*selected));
        lifecycle_.markFailed();
        return InitResult::Err(RuntimeInitError::EnvironmentLoadFailed);
      }
      environmentLightingResources_.emplace(std::move(realized.value()));
      ++environmentRevision_;
      loadedEnvironment.reset();
    }
  }

  // Plan 0052 P9: the scene moves to the heap -- its address must survive
  // this RuntimeApplication's own move, since the operation boundary
  // borrows it -- and the boundary is built over it, both before the
  // publish, so the publish itself allocates nothing.
  auto bakedScene = std::make_unique<atlantis::world::BakedScene>(std::move(outcome.scene));
  atlantis::world::access::RuntimeWorldAccess access(*bakedScene);

  // Publish -- only now, both fully built (D10 step (g)). scene_ and
  // worldAccess_ take what was built above by noexcept moves. meshResourceMap_
  // is a plain std::unordered_map, whose own move-assignment is not
  // deleted, so plain assignment is correct there. Both steps are
  // proven noexcept at compile time by the two static_asserts above
  // this file's own anonymous namespace -- this two-step publish is
  // genuinely atomic in effect (if the first step runs, it cannot
  // throw, and the second cannot throw either), not merely assumed
  // safe; no catch/rollback exists here because none is needed.
  scene_ = std::move(bakedScene);
  localShadowLight_ = outcome.localShadowLight;
  planarReceiver_ = outcome.planarReceiver;
  liveView_.planarResources = {};
  worldAccess_.emplace(std::move(access));  // Plan 0052 P9: the client boundary over scene_
  seedEntityLifecycleState();
  meshResourceMap_ = std::move(outcome.meshResourceMap);
  materialDataMap_ = std::move(outcome.materialDataMap);
  textureDataMap_ = std::move(outcome.textureDataMap);
  pickGeometry_ = std::move(outcome.pickGeometry);  // Plan 0062 P5
  diffuseGiSurfaceCache_ = std::move(outcome.diffuseGiSurfaceCache);
  diffuseGiVoxelCache_ = outcome.diffuseGiVoxelCache
                             ? std::make_shared<const StaticVoxelSceneCache>(std::move(*outcome.diffuseGiVoxelCache))
                             : nullptr;
  if (diffuseGiScroller_) diffuseGiScroller_->invalidate(sceneGeneration_ + 1U);
  hasDiffuseGiRequestedCenter_ = false;
  hasDiffuseGiFarRequestedCenter_ = false;
  hasDiffuseGiFarFieldRequestedCenter_ = false;
  diffuseGiUploadRevision_ = 1U;
  diffuseGiFarUploadRevision_ = 1U;
  diffuseGiFarFieldUploadRevision_ = 1U;
  diffuseGiExtraMeshes_.clear();
  diffuseGiTexColorCache_.clear();
  pickGeometryRetained_ = config.retainPickGeometry;
  preferredPresentMode_ = config.presentMode;
  lastRenderStats_.activePresentMode = preferredPresentMode_;
  hostedPlaytest_ = config.parentWindow.has_value();
  viewportVisibilityEnabled_ = config.parentWindow.has_value() && pickGeometryRetained_;  // Spec 0064 / ADR-0128 D2
  sceneGuid_ = outcome.sceneGuid;
  assetCatalogPath_ = config.assetCatalogPath;  // Plan 0065 P4: a reload resolves through it
  environmentData_ = std::move(loadedEnvironment);
  animationHost_.loadForScene(assetCatalogPath_, meshResourceMap_);
  if (!outcome.parentLinks.empty()) {
    for (const auto& link : outcome.parentLinks) {
      if (const auto it = entityLifecycle_.find(link.childGuid); it != entityLifecycle_.end()) {
        it->second.parentGuid = link.parentGuid;
      }
    }
    animationHost_.registerSceneHierarchy(*scene_, outcome.parentLinks);
  }
  if (!outcome.rigCandidates.empty()) {
    animationHost_.autoBindSceneCharacterRigs(*scene_, outcome.rigCandidates);
  }

  // Plan 0044 P9 (ruling O2): a scene whose active camera turns bloom on
  // needs the bloom Pipelines; without them, fail by name rather than
  // silently rendering the scene without its bloom.
  if (const auto activeCamera = collectActiveCamera(*scene_); activeCamera.has_value()) {
    sceneWantsBloom_ = activeCamera->camera.bloom.strength > 0.0f;
  }
  if (sceneWantsBloom_ && !renderPipeline_->hasBloomPipelines()) {
    ATLANTIS_LOG_ERROR("The scene's camera turns bloom on, but no bloom shader paths are configured");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::BloomConfigInvalid);
  }
  detail::populateShaderArtifactTable(config, renderPipeline_->shaders(), includeDeferred);
  // Spec 0313 / ADR 0347: load terrain splatting Forward IBL & DirectLit shader pairs from the manifest table.
  {
    auto& sh = renderPipeline_->shaders();
    if (const auto* iblArt = sh.findArtifact("pbr_terrain_splat_ibl")) {
      auto vs = loadSpirvFile(iblArt->vertexSpirv.string());
      auto fs = loadSpirvFile(iblArt->fragmentSpirv.string());
      if (vs.has_value() && fs.has_value()) {
        sh.pbrTerrainSplatIbl = {sh.pbrDirectLitNormalMap.layout, std::move(*vs), std::move(*fs)};
      }
    }
    if (const auto* directArt = sh.findArtifact("pbr_terrain_splat_direct_lit")) {
      auto vs = loadSpirvFile(directArt->vertexSpirv.string());
      auto fs = loadSpirvFile(directArt->fragmentSpirv.string());
      if (vs.has_value() && fs.has_value()) {
        sh.pbrTerrainSplatDirectLit = {sh.pbrDirectLitNormalMap.layout, std::move(*vs), std::move(*fs)};
      }
    }
    // Spec 0336 / ADR 0370: load 8-layer Texture2DArray terrain splatting shaders and base-blend shader.
    if (const auto* arrIblArt = sh.findArtifact("pbr_terrain_splat_array_ibl")) {
      auto vs = loadSpirvFile(arrIblArt->vertexSpirv.string());
      auto fs = loadSpirvFile(arrIblArt->fragmentSpirv.string());
      if (vs.has_value() && fs.has_value()) {
        sh.pbrTerrainSplatArrayIbl = {sh.pbrDirectLitNormalMap.layout, std::move(*vs), std::move(*fs)};
      }
    }
    if (const auto* arrDirectArt = sh.findArtifact("pbr_terrain_splat_array_direct_lit")) {
      auto vs = loadSpirvFile(arrDirectArt->vertexSpirv.string());
      auto fs = loadSpirvFile(arrDirectArt->fragmentSpirv.string());
      if (vs.has_value() && fs.has_value()) {
        sh.pbrTerrainSplatArrayDirectLit = {sh.pbrDirectLitNormalMap.layout, std::move(*vs), std::move(*fs)};
      }
    }
    if (const auto* tbArt = sh.findArtifact("deferred/terrain_base_blend")) {
      terrainBlendHost_.setShaderPaths(tbArt->vertexSpirv.string(), tbArt->fragmentSpirv.string());
    }
    if (const auto* fCull = sh.findComputeArtifact("foliage_scatter/cull");
        const auto* fDef = sh.findArtifact("foliage_scatter/deferred")) {
      const auto* fFwd = sh.findArtifact("foliage_scatter/forward");
      if (fCull != nullptr && fDef != nullptr) {
        foliageFieldHost_.setShaderPaths(
            fCull->string(), fDef->vertexSpirv.string(), fDef->fragmentSpirv.string(),
            fFwd != nullptr ? fFwd->fragmentSpirv.string() : std::string{});
      }
    }
  }
  if (!config.shaderManifestPath.empty()) {
    if (auto manifest = atlantis::shader_system::loadShaderManifest(config.shaderManifestPath); manifest.isOk()) {
      const auto vs = manifest.value().resolveVertexSpirv("editor_ui");
      const auto fs = manifest.value().resolveFragmentSpirv("editor_ui");
      if (vs.has_value() && fs.has_value()) hudHost_.setShaderPaths(vs->string(), fs->string());
      const auto uiVs = manifest.value().resolveVertexSpirv("ui_batch");
      const auto uiFs = manifest.value().resolveFragmentSpirv("ui_batch");
      if (uiVs.has_value() && uiFs.has_value()) uiRenderHost_.setShaderPaths(uiVs->string(), uiFs->string());
      const auto decalVs = manifest.value().resolveVertexSpirv("projected_decal");
      const auto decalFs = manifest.value().resolveFragmentSpirv("projected_decal");
      const auto waterVs = manifest.value().resolveVertexSpirv("water_surface");
      const auto waterFs = manifest.value().resolveFragmentSpirv("water_surface");
      const auto waterGiFs = manifest.value().resolveFragmentSpirv("deferred/water_surface_gi");
      const auto copyVs = manifest.value().resolveVertexSpirv("temporal_antialiasing/composite");
      const auto copyFs = manifest.value().resolveFragmentSpirv("temporal_antialiasing/composite");
      if (decalVs.has_value() && decalFs.has_value() && copyVs.has_value() && copyFs.has_value()) {
        decalHost_.setShaderPaths(decalVs->string(), decalFs->string(), copyVs->string(), copyFs->string());
      }
      const auto pbrDecalAccumVs = manifest.value().resolveVertexSpirv("deferred/pbr_decal_accum");
      const auto pbrDecalAccumFs = manifest.value().resolveFragmentSpirv("deferred/pbr_decal_accum");
      const auto pbrDecalSurfVs = manifest.value().resolveVertexSpirv("deferred/pbr_decal_apply_surface");
      const auto pbrDecalSurfFs = manifest.value().resolveFragmentSpirv("deferred/pbr_decal_apply_surface");
      const auto pbrDecalShadFs = manifest.value().resolveFragmentSpirv("deferred/pbr_decal_apply_shading");
      if (pbrDecalAccumVs && pbrDecalAccumFs && pbrDecalSurfVs && pbrDecalSurfFs && pbrDecalShadFs) {
        decalHost_.setDeferredPbrShaderPaths(pbrDecalAccumVs->string(), pbrDecalAccumFs->string(),
                                             pbrDecalSurfVs->string(), pbrDecalSurfFs->string(),
                                             pbrDecalShadFs->string());
      }
      if (waterVs.has_value() && waterFs.has_value() && copyVs.has_value() && copyFs.has_value()) {
        waterHost_.setShaderPaths(waterVs->string(), waterFs->string(), copyVs->string(), copyFs->string(),
                                  waterGiFs ? waterGiFs->string() : std::string{});
      }
      const auto vfxVs = manifest.value().resolveVertexSpirv("vfx_particle");
      const auto vfxFs = manifest.value().resolveFragmentSpirv("vfx_particle");
      if (vfxVs.has_value() && vfxFs.has_value()) {
        vfxHost_.setShaderPaths(vfxVs->string(), vfxFs->string());
      }
      const auto vfxSoftVs = manifest.value().resolveVertexSpirv("vfx_particle_soft");
      const auto vfxSoftFs = manifest.value().resolveFragmentSpirv("vfx_particle_soft");
      const auto vfxRibVs = manifest.value().resolveVertexSpirv("vfx_ribbon");
      const auto vfxRibFs = manifest.value().resolveFragmentSpirv("vfx_ribbon");
      const auto vfxRibSoftVs = manifest.value().resolveVertexSpirv("vfx_ribbon_soft");
      const auto vfxRibSoftFs = manifest.value().resolveFragmentSpirv("vfx_ribbon_soft");
      vfxHost_.setF2ShaderPaths(
          vfxSoftVs ? vfxSoftVs->string() : std::string{}, vfxSoftFs ? vfxSoftFs->string() : std::string{},
          vfxRibVs ? vfxRibVs->string() : std::string{}, vfxRibFs ? vfxRibFs->string() : std::string{},
          vfxRibSoftVs ? vfxRibSoftVs->string() : std::string{}, vfxRibSoftFs ? vfxRibSoftFs->string() : std::string{},
          copyVs ? copyVs->string() : std::string{}, copyFs ? copyFs->string() : std::string{});
      const auto vfxMeshVs = manifest.value().resolveVertexSpirv("vfx_mesh");
      const auto vfxMeshFs = manifest.value().resolveFragmentSpirv("vfx_mesh");
      if (vfxMeshVs.has_value() && vfxMeshFs.has_value()) {
        vfxHost_.setMeshShaderPaths(vfxMeshVs->string(), vfxMeshFs->string());
      }
      const auto vfxGpuSimCs = manifest.value().resolveComputeSpirv("vfx/gpu_sim");
      const auto vfxGpuVs = manifest.value().resolveVertexSpirv("vfx_gpu_particle");
      const auto vfxGpuFs = manifest.value().resolveFragmentSpirv("vfx_gpu_particle");
      if (vfxGpuSimCs.has_value() && vfxGpuVs.has_value() && vfxGpuFs.has_value()) {
        vfxHost_.setGpuShaderPaths(vfxGpuSimCs->string(), vfxGpuVs->string(), vfxGpuFs->string());
      }
      const auto vfxGiFs = manifest.value().resolveFragmentSpirv("deferred/vfx_particle_gi");
      const auto vfxSoftGiFs = manifest.value().resolveFragmentSpirv("deferred/vfx_particle_soft_gi");
      const auto vfxRibGiFs = manifest.value().resolveFragmentSpirv("deferred/vfx_ribbon_gi");
      const auto vfxRibSoftGiFs = manifest.value().resolveFragmentSpirv("deferred/vfx_ribbon_soft_gi");
      const auto vfxMeshGiFs = manifest.value().resolveFragmentSpirv("deferred/vfx_mesh_gi");
      const auto vfxGpuGiFs = manifest.value().resolveFragmentSpirv("deferred/vfx_gpu_particle_gi");
      vfxHost_.setGiFragmentPaths(
          vfxGiFs ? vfxGiFs->string() : std::string{},
          vfxSoftGiFs ? vfxSoftGiFs->string() : std::string{},
          vfxRibGiFs ? vfxRibGiFs->string() : std::string{},
          vfxRibSoftGiFs ? vfxRibSoftGiFs->string() : std::string{},
          vfxMeshGiFs ? vfxMeshGiFs->string() : std::string{},
          vfxGpuGiFs ? vfxGpuGiFs->string() : std::string{});
    }
  } else {
    const auto* decalArt = renderPipeline_->shaders().findArtifact("projected_decal");
    const auto* waterArt = renderPipeline_->shaders().findArtifact("water_surface");
    const auto* copyArt = renderPipeline_->shaders().findArtifact("temporal_antialiasing/composite");
    if (decalArt != nullptr && copyArt != nullptr) {
      decalHost_.setShaderPaths(decalArt->vertexSpirv.string(), decalArt->fragmentSpirv.string(),
                                copyArt->vertexSpirv.string(), copyArt->fragmentSpirv.string());
    }
    const auto* pbrDecalAccumArt = renderPipeline_->shaders().findArtifact("deferred/pbr_decal_accum");
    const auto* pbrDecalSurfArt = renderPipeline_->shaders().findArtifact("deferred/pbr_decal_apply_surface");
    const auto* pbrDecalShadArt = renderPipeline_->shaders().findArtifact("deferred/pbr_decal_apply_shading");
    if (pbrDecalAccumArt != nullptr && pbrDecalSurfArt != nullptr && pbrDecalShadArt != nullptr) {
      decalHost_.setDeferredPbrShaderPaths(pbrDecalAccumArt->vertexSpirv.string(),
                                           pbrDecalAccumArt->fragmentSpirv.string(),
                                           pbrDecalSurfArt->vertexSpirv.string(),
                                           pbrDecalSurfArt->fragmentSpirv.string(),
                                           pbrDecalShadArt->fragmentSpirv.string());
    }
    if (waterArt != nullptr && copyArt != nullptr) {
      const auto* waterGiArt = renderPipeline_->shaders().findArtifact("deferred/water_surface_gi");
      waterHost_.setShaderPaths(waterArt->vertexSpirv.string(), waterArt->fragmentSpirv.string(),
                                copyArt->vertexSpirv.string(), copyArt->fragmentSpirv.string(),
                                waterGiArt ? waterGiArt->fragmentSpirv.string() : std::string{});
    }
    const auto* vfxArt = renderPipeline_->shaders().findArtifact("vfx_particle");
    if (vfxArt != nullptr) {
      vfxHost_.setShaderPaths(vfxArt->vertexSpirv.string(), vfxArt->fragmentSpirv.string());
    }
    const auto* vfxSoftArt = renderPipeline_->shaders().findArtifact("vfx_particle_soft");
    const auto* vfxRibArt = renderPipeline_->shaders().findArtifact("vfx_ribbon");
    const auto* vfxRibSoftArt = renderPipeline_->shaders().findArtifact("vfx_ribbon_soft");
    vfxHost_.setF2ShaderPaths(
        vfxSoftArt ? vfxSoftArt->vertexSpirv.string() : std::string{},
        vfxSoftArt ? vfxSoftArt->fragmentSpirv.string() : std::string{},
        vfxRibArt ? vfxRibArt->vertexSpirv.string() : std::string{},
        vfxRibArt ? vfxRibArt->fragmentSpirv.string() : std::string{},
        vfxRibSoftArt ? vfxRibSoftArt->vertexSpirv.string() : std::string{},
        vfxRibSoftArt ? vfxRibSoftArt->fragmentSpirv.string() : std::string{},
        copyArt ? copyArt->vertexSpirv.string() : std::string{},
        copyArt ? copyArt->fragmentSpirv.string() : std::string{});
    const auto* vfxMeshArt = renderPipeline_->shaders().findArtifact("vfx_mesh");
    if (vfxMeshArt != nullptr) {
      vfxHost_.setMeshShaderPaths(vfxMeshArt->vertexSpirv.string(), vfxMeshArt->fragmentSpirv.string());
    }
    const auto* vfxGpuArt = renderPipeline_->shaders().findArtifact("vfx_gpu_particle");
    if (vfxGpuArt != nullptr) {
      const auto simPath = vfxGpuArt->vertexSpirv.parent_path() / "vfx_gpu_sim.comp.spv";
      if (std::filesystem::exists(simPath)) {
        vfxHost_.setGpuShaderPaths(simPath.string(), vfxGpuArt->vertexSpirv.string(),
                                   vfxGpuArt->fragmentSpirv.string());
      }
    }
    const auto* vfxGiArt = renderPipeline_->shaders().findArtifact("deferred/vfx_particle_gi");
    const auto* vfxSoftGiArt = renderPipeline_->shaders().findArtifact("deferred/vfx_particle_soft_gi");
    const auto* vfxRibGiArt = renderPipeline_->shaders().findArtifact("deferred/vfx_ribbon_gi");
    const auto* vfxRibSoftGiArt = renderPipeline_->shaders().findArtifact("deferred/vfx_ribbon_soft_gi");
    const auto* vfxMeshGiArt = renderPipeline_->shaders().findArtifact("deferred/vfx_mesh_gi");
    const auto* vfxGpuGiArt = renderPipeline_->shaders().findArtifact("deferred/vfx_gpu_particle_gi");
    vfxHost_.setGiFragmentPaths(
        vfxGiArt ? vfxGiArt->fragmentSpirv.string() : std::string{},
        vfxSoftGiArt ? vfxSoftGiArt->fragmentSpirv.string() : std::string{},
        vfxRibGiArt ? vfxRibGiArt->fragmentSpirv.string() : std::string{},
        vfxRibSoftGiArt ? vfxRibSoftGiArt->fragmentSpirv.string() : std::string{},
        vfxMeshGiArt ? vfxMeshGiArt->fragmentSpirv.string() : std::string{},
        vfxGpuGiArt ? vfxGpuGiArt->fragmentSpirv.string() : std::string{});
  }
  vfxHost_.configureDeviceCapabilities(device_->computeCapabilities().supported);
  if (!assetCatalogPath_.empty()) {
    vfxHost_.setAssetCatalogPath(assetCatalogPath_);
  }

  lifecycle_.markRunning();
  return atlantis::Result<std::monostate, RuntimeInitError>::Ok(std::monostate{});
}

std::vector<atlantis::asset_system::AssetId> loadedMaterialIdsOnly(
    const std::vector<atlantis::asset_system::AssetId>& referenced,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData>& loaded) {
  std::vector<atlantis::asset_system::AssetId> realizable;
  realizable.reserve(referenced.size());
  for (const atlantis::asset_system::AssetId id : referenced) {
    if (loaded.contains(id)) realizable.push_back(id);
  }
  return realizable;
}

atlantis::Result<RuntimeApplication, RuntimeInitError> createRuntimeApplication(const BootstrapConfig& config) {
  // Step 1: Platform session -- created before RuntimeApplication exists,
  // so platformSession_ can be move-CONSTRUCTED directly into it below.
  // On Err, no RuntimeApplication is ever constructed; there is nothing
  // to tear down.
  atlantis::platform::WindowOptions windowOptions;
  if (config.requestedClientWidth > 0 && config.requestedClientHeight > 0) {
    windowOptions.requestedClientSize =
        atlantis::platform::ClientSize{config.requestedClientWidth, config.requestedClientHeight};
  }
  // Spec 0064 / ADR-0126 D1: child-window mode under the given parent (ignored in headless mode).
  if (!config.headless && config.parentWindow.has_value()) {
    windowOptions.parent = atlantis::platform::NativeWindowHandle{
        atlantis::platform::PlatformKind::Windows, reinterpret_cast<void*>(static_cast<std::uintptr_t>(*config.parentWindow)),
        nullptr};
  }
  auto sessionResult = createPlatformSession(windowOptions);
  if (sessionResult.isErr()) {
    ATLANTIS_LOG_ERROR("createPlatformSession() failed");
    return atlantis::Result<RuntimeApplication, RuntimeInitError>::Err(RuntimeInitError::PlatformInitFailed);
  }

  RuntimeApplication app(std::move(sessionResult.value()));
  app.lifecycle_.beginInitializing();
  auto result = app.initializeSteps(config);
  if (result.isErr()) {
    return atlantis::Result<RuntimeApplication, RuntimeInitError>::Err(result.error());
  }
  return atlantis::Result<RuntimeApplication, RuntimeInitError>::Ok(std::move(app));
}

bool RuntimeApplication::shouldContinue() const noexcept {
  return !platform::shouldQuit() && !closeRequested_ && lifecycle_.state() != RuntimeLifecycleState::Failed;
}

RuntimeApplication::EndpointSlot::EndpointSlot(EndpointSlot&& other) noexcept {
  ATLANTIS_CHECK_MSG(other.endpoint == nullptr,
                     "a RuntimeApplication whose client endpoint exists is never moved (Spec 0054 Correction J1)");
}

std::unique_ptr<atlantis::connection::RuntimeConnection> RuntimeApplication::openConnection() {
  ATLANTIS_CHECK_MSG(worldAccess_.has_value(), "openConnection(): no scene is loaded");
  if (!endpoint_.endpoint) endpoint_.endpoint = std::make_unique<atlantis::connection::InProcessEndpoint>(*worldAccess_);
  return endpoint_.endpoint->open();
}

bool RuntimeApplication::requestSceneReload(atlantis::asset_system::ValidatedSceneData scene) {
  // The untracked library entry must never silently displace a tracked client.
  if (!worldAccess_ || reloadsStopped_ || pendingReloadId_ || lifecycle_.state() == RuntimeLifecycleState::Failed) return false;
  pendingSceneReload_.emplace(std::move(scene));
  return true;
}

Result<std::optional<connection::authoring::ApplyId>, std::monostate> RuntimeApplication::requestSceneReload(
    connection::authoring::ApplyId id, atlantis::asset_system::ValidatedSceneData scene) {
  using R = Result<std::optional<connection::authoring::ApplyId>, std::monostate>;
  if (!worldAccess_ || reloadsStopped_ || lifecycle_.state() == RuntimeLifecycleState::Failed) return R::Err({});
  ATLANTIS_CHECK_MSG(!reloadResult_, "host consumes the executed result before the next request batch");
  const auto displaced = pendingReloadId_;
  pendingSceneReload_.emplace(std::move(scene));
  pendingReloadId_ = id;
  return R::Ok(displaced);
}
std::optional<RuntimeApplication::ReloadResult> RuntimeApplication::takeSceneReloadResult() {
  return std::exchange(reloadResult_, std::nullopt);
}
void RuntimeApplication::stopSceneReloads() {
  reloadsStopped_ = true;
  if (pendingReloadId_) {
    ATLANTIS_CHECK_MSG(!reloadResult_, "consume executed result before orderly stop");
    reloadResult_.emplace(*pendingReloadId_, Result<std::uint64_t, connection::authoring::ReloadError>::Err(
        connection::authoring::ReloadError::RuntimeStopped));
  }
  pendingReloadId_.reset(); pendingSceneReload_.reset();
}

connection::EffectiveSceneEnvironment RuntimeApplication::sceneEnvironment() const noexcept {
  return {activeEnvironment_.has_value(), activeEnvironment_ ? activeEnvironment_->asset : std::nullopt};
}

bool RuntimeApplication::hasLookLut(const asset_system::AssetGuid& asset) const {
  const auto catalog = asset_system::loadAssetCatalog(assetCatalogPath_);
  const auto* record = catalog.isOk() ? catalog.value().find(asset_system::assetKey(asset)) : nullptr;
  if (!record || record->type != asset_system::CatalogAssetType::Texture ||
      record->artifactSchema != asset_system::kLookLutTextureArtifactSchemaVersion) return false;
  const auto table = asset_system::loadTextureAsset(record->artifact, record->metadata);
  return table.isOk() && table.value().layout == asset_system::TextureDataLayout::LookLutRgba16Float;
}

bool RuntimeApplication::hasSceneEnvironment(const asset_system::AssetGuid& asset) const {
  return sceneEnvironmentCatalog_ && selectSceneEnvironment(*sceneEnvironmentCatalog_, asset).has_value();
}

Result<EnvironmentLightingResources, connection::authoring::ReloadError>
RuntimeApplication::uploadSceneEnvironment(const asset_system::EnvironmentAssetData& data) {
  using Error = connection::authoring::ReloadError;
  using UploadResult = Result<EnvironmentLightingResources, Error>;
  auto candidate = realizeEnvironmentCandidate(*device_, data);
  if (candidate.isErr()) return UploadResult::Err(Error::RenderPreparationFailed);
  auto target = device_->createOffscreenTarget({.extent = {1, 1}, .debugName = ATL_DEBUG_NAME("environment_upload")});
  if (target.isErr()) return UploadResult::Err(Error::RenderPreparationFailed);
  auto attachment = target.value()->acquireTarget();
  auto commands = device_->createCommandList();
  if (attachment.isErr() || commands.isErr()) return UploadResult::Err(Error::RenderPreparationFailed);
  recordEnvironmentUploads(*commands.value(), candidate.value());
  const auto submitted = device_->submit(std::move(commands.value()), *attachment.value());
  if (submitted.isErr()) {
    if (submitted.error() == rhi::SubmitError::DeviceLost) {
      lifecycle_.markFailed();
      return UploadResult::Err(Error::RuntimeStopped);
    }
    return UploadResult::Err(Error::RenderPreparationFailed);
  }
  if (device_->waitIdle().isErr()) {
    incompleteEnvironmentUpload_.emplace(std::move(candidate.value()), std::move(target.value()),
                                         std::move(attachment.value()));
    lifecycle_.markFailed();
    return UploadResult::Err(Error::RuntimeStopped);
  }
  return UploadResult::Ok(std::move(candidate.value().resources));
}

const char* toString(SceneSwitchError error) noexcept {
  switch (error) {
    case SceneSwitchError::NotFound: return "NotFound";
    case SceneSwitchError::Busy: return "Busy";
    case SceneSwitchError::PreparationFailed: return "PreparationFailed";
    case SceneSwitchError::DeviceFailed: return "DeviceFailed";
  }
  return "Unknown";
}

bool RuntimeApplication::hasCatalogScene(const atlantis::asset_system::AssetGuid& targetSceneGuid) const {
  if (assetCatalogPath_.empty()) return false;
  const auto catalog = asset_system::loadAssetCatalog(assetCatalogPath_);
  if (catalog.isErr()) return false;
  const auto* record = catalog.value().find(targetSceneGuid);
  return record != nullptr && record->type == asset_system::CatalogAssetType::Scene;
}

Result<std::uint64_t, SceneSwitchError> RuntimeApplication::switchToCatalogScene(
    const atlantis::asset_system::AssetGuid& targetSceneGuid) {
  using R = Result<std::uint64_t, SceneSwitchError>;
  if (lifecycle_.state() == RuntimeLifecycleState::Failed) return R::Err(SceneSwitchError::DeviceFailed);
  if (!worldAccess_ || !device_ || !renderPipeline_ || reloadsStopped_ || pendingReloadId_ || pendingSceneReload_) {
    return R::Err(SceneSwitchError::Busy);
  }
  if (assetCatalogPath_.empty()) return R::Err(SceneSwitchError::NotFound);

  // Reuse preloaded scene payload when available to avoid synchronous disk/decode hitches (Spec 0232 R2).
  if (const auto preIt = preloadedScenes_.find(asset_system::assetKey(targetSceneGuid));
      preIt != preloadedScenes_.end()) {
    atlantis::asset_system::ValidatedSceneData preloadedCopy = preIt->second;
    return performSceneSwap(std::move(preloadedCopy), targetSceneGuid, std::nullopt, true);
  }

  const auto catalog = asset_system::loadAssetCatalog(assetCatalogPath_);
  if (catalog.isErr()) {
    ATLANTIS_LOG_ERROR("scene switch failed: cannot load asset catalog '{}'", assetCatalogPath_);
    return R::Err(SceneSwitchError::PreparationFailed);
  }
  const auto* record = catalog.value().find(targetSceneGuid);
  if (record == nullptr || record->type != asset_system::CatalogAssetType::Scene) {
    return R::Err(SceneSwitchError::NotFound);
  }
  auto decoded = decodeCatalogScene(catalog.value(), targetSceneGuid);
  if (decoded.isErr()) {
    const auto err = decoded.error();
    ATLANTIS_LOG_ERROR("scene switch decode failed for {}: {}", asset_system::toString(targetSceneGuid), toString(err));
    if (err == RuntimeInitError::SceneNotInCatalog || err == RuntimeInitError::DependencyTypeMismatch) {
      return R::Err(SceneSwitchError::NotFound);
    }
    return R::Err(SceneSwitchError::PreparationFailed);
  }
  return performSceneSwap(std::move(decoded.value()), targetSceneGuid, std::nullopt, true);
}

void RuntimeApplication::performPendingSceneReload() {
  const atlantis::asset_system::ValidatedSceneData scene = std::move(*pendingSceneReload_);
  pendingSceneReload_.reset();
  const auto applyId = std::exchange(pendingReloadId_, std::nullopt);
  (void)performSceneSwap(std::move(scene), std::nullopt, applyId, false);
}

Result<std::uint64_t, SceneSwitchError> RuntimeApplication::performSceneSwap(
    atlantis::asset_system::ValidatedSceneData scene,
    std::optional<atlantis::asset_system::AssetGuid> newSceneGuid,
    std::optional<connection::authoring::ApplyId> applyId,
    bool clearHud) {
  ATL_PROFILE_SCOPE("SceneReload");
  using R = Result<std::uint64_t, SceneSwitchError>;
  namespace ac = connection::authoring;
  const auto failed = [&](ac::ReloadError error, std::string_view detail,
                          std::optional<ac::SceneEnvironmentApplyDetail> environmentDetail = {}) -> R {
    if (applyId) {
      reloadResult_.emplace(*applyId, Result<std::uint64_t, ac::ReloadError>::Err(error), environmentDetail);
      ATLANTIS_LOG_ERROR("apply {} failed ({}): {}", connection::authoring::toString(*applyId),
                         connection::authoring::toString(error), detail);
    } else {
      ATLANTIS_LOG_ERROR("scene reload failed: {}", detail);
    }
    return R::Err(error == ac::ReloadError::RuntimeStopped ? SceneSwitchError::DeviceFailed
                                                           : SceneSwitchError::PreparationFailed);
  };

  const auto selected = scene.environment();
  auto environment = selected && sceneEnvironmentCatalog_ ? selectSceneEnvironment(*sceneEnvironmentCatalog_, *selected)
                                                           : startupEnvironment_;
  const auto environmentFailed = [&](ac::SceneEnvironmentFailure reason, ac::ReloadError error) -> R {
    const auto guid = selected ? asset_system::toString(*selected) : std::string("Inherit");
    ATLANTIS_LOG_ERROR("scene environment {} Apply: {}", guid, ac::toString(reason));
    return failed(error, ac::toString(reason), ac::SceneEnvironmentApplyDetail{{selected}, reason});
  };
  if (selected && (!environment || !environment->asset)) {
    return environmentFailed(ac::SceneEnvironmentFailure::Unavailable, ac::ReloadError::ScenePreparationFailed);
  }
  if (activeEnvironment_.has_value() != environment.has_value()) {
    return environmentFailed(ac::SceneEnvironmentFailure::BuildOpenRequired, ac::ReloadError::RenderPreparationFailed);
  }
  const bool switching = environment != activeEnvironment_;

  // Resolve, load what is missing and bake -- nothing of this application is touched yet.
  const LoadedSceneResources loaded{meshResourceMap_, materialDataMap_, textureDataMap_};
  const bool retainForReload = pickGeometryRetained_ || (diffuseGiMode_ != DiffuseGiMode::Legacy);
  auto loadResult = loadSceneForReload(assetCatalogPath_, scene, loaded, device_.get(),
                                       renderPipeline_->shaders().minimalMesh.layout, retainForReload);
  if (loadResult.isErr()) {
    return failed(connection::authoring::ReloadError::ScenePreparationFailed, toString(loadResult.error()));
  }
  SceneReloadOutcome& outcome = loadResult.value();

  bool wantsBloom = false;
  if (const auto activeCamera = collectActiveCamera(outcome.scene); activeCamera.has_value()) {
    wantsBloom = activeCamera->camera.bloom.strength > 0.0f;
  }
  if (wantsBloom && !renderPipeline_->hasBloomPipelines()) {
    return failed(connection::authoring::ReloadError::RenderPreparationFailed,
                  "its camera turns bloom on, but no bloom shader paths are configured");
  }
  std::optional<atlantis::renderer::BloomTargets> newBloomTargets;
  if (wantsBloom && !liveView_.bloomTargets.has_value() && liveView_.lastSeenExtent.has_value()) {
    auto created = atlantis::renderer::createBloomTargets(*device_, *liveView_.lastSeenExtent, nullptr, false);
    if (created.isErr()) {
      return failed(connection::authoring::ReloadError::RenderPreparationFailed, "createBloomTargets() failed");
    }
    newBloomTargets.emplace(std::move(created.value()));
  }

  std::optional<EnvironmentLightingResources> newEnvironment;
  if (switching) {
    if (incompleteRenderLook_ || incompleteEnvironmentUpload_) {
      return environmentFailed(ac::SceneEnvironmentFailure::PreparationFailed, ac::ReloadError::RuntimeStopped);
    }
    auto data = loadSceneEnvironment(*environment, assetCatalogPath_);
    if (!data) {
      return environmentFailed(ac::SceneEnvironmentFailure::Unavailable, ac::ReloadError::ScenePreparationFailed);
    }
    auto uploaded = uploadSceneEnvironment(*data);
    if (uploaded.isErr()) {
      return environmentFailed(ac::SceneEnvironmentFailure::PreparationFailed, uploaded.error());
    }
    newEnvironment.emplace(std::move(uploaded.value()));
  }

  auto bakedScene = std::make_unique<atlantis::world::BakedScene>(std::move(outcome.scene));
  atlantis::world::access::RuntimeWorldAccess access(*bakedScene);

  if (device_->waitIdle().isErr()) {
    lifecycle_.markFailed();
    return failed(connection::authoring::ReloadError::RuntimeStopped,
                  "waitIdle() failed at the scene reload swap -- treated as fatal");
  }

  bool wantsCascades = false;
  for (const auto& light : collectLights(*bakedScene)) {
    if (light.light.kind == world::LightKind::Directional && light.light.shadowCascadeDistance > 0.0f) {
      wantsCascades = true;
      break;
    }
  }
  if (!renderPipeline_->resetViewForSceneReload(liveView_, outcome.localShadowLight.has_value(),
                                                std::move(newBloomTargets), wantsBloom, wantsCascades)) {
    lifecycle_.markFailed();
    return failed(connection::authoring::ReloadError::RuntimeStopped, "cannot restore the Forward material table");
  }

  if (endpoint_.endpoint) endpoint_.endpoint->detach();
  worldAccess_ = std::move(access);
  scene_ = std::move(bakedScene);
  localShadowLight_ = outcome.localShadowLight;
  planarReceiver_ = outcome.planarReceiver;
  if (endpoint_.endpoint) endpoint_.endpoint->attach(*worldAccess_);
  seedEntityLifecycleState();
  cancelSceneScopedAsyncLoadsOnSwap();

  std::unordered_set<atlantis::asset_system::AssetId> meshes(outcome.meshes.begin(), outcome.meshes.end());
  std::unordered_set<atlantis::asset_system::AssetId> materials(outcome.materials.begin(), outcome.materials.end());
  std::unordered_set<atlantis::asset_system::AssetId> textures(outcome.textures.begin(), outcome.textures.end());
  for (const auto& [id, count] : dynamicMeshPins_) {
    if (count > 0u) meshes.insert(id);
  }
  for (const auto& [id, count] : dynamicMaterialPins_) {
    if (count > 0u) materials.insert(id);
  }
  for (const auto& [id, count] : dynamicTexturePins_) {
    if (count > 0u) textures.insert(id);
  }
  const auto unreferenced = [](const auto& kept) {
    return [&kept](const auto& entry) { return !kept.contains(entry.first); };
  };
  lodHost_.clearGroups();
  lodMeshPins_.clear();
  lightHost_.clearAll();
  animationHost_.clear();
  if (clearHud) {
    hudHost_.setCommands({});
    uiRenderHost_.clearBatches();
    decalHost_.clearDecals();
    decalHost_.clearPbrDecals();
    waterHost_.clearWaterSurfaces();
    terrainBlendHost_.clearBaseBlend();
    foliageFieldHost_.clearFoliageField();
    vfxEntityAttachments_.clear();
    vfxHost_.setSceneGeneration(sceneGeneration_ + 1U);
    windHost_.clearAll();
  }
  std::erase_if(meshResourceMap_, unreferenced(meshes));
  std::erase_if(pickGeometry_, unreferenced(meshes));
  std::erase_if(materialDataMap_, unreferenced(materials));
  std::erase_if(materialResourceMap_, unreferenced(materials));
  std::erase_if(samplerResourceMap_, unreferenced(materials));
  std::erase_if(textureDataMap_, unreferenced(textures));
  std::erase_if(sampledTextureResourceMap_, unreferenced(textures));
  for (auto& [id, mesh] : outcome.newMeshes) meshResourceMap_.emplace(id, std::move(mesh));
  for (auto& [id, geometry] : outcome.newPickGeometry) pickGeometry_.emplace(id, std::move(geometry));
  for (auto& [id, material] : outcome.newMaterials) materialDataMap_.emplace(id, std::move(material));
  for (auto& [id, texture] : outcome.newTextures) textureDataMap_.emplace(id, std::move(texture));
  animationHost_.loadForScene(assetCatalogPath_, meshResourceMap_);
  if (const auto parentLinks = collectSceneParentLinks(scene); !parentLinks.empty()) {
    for (const auto& link : parentLinks) {
      if (const auto it = entityLifecycle_.find(link.childGuid); it != entityLifecycle_.end()) {
        it->second.parentGuid = link.parentGuid;
      }
    }
    animationHost_.registerSceneHierarchy(*scene_, parentLinks);
  }
  if (const auto rigCandidates = collectSceneRigCandidates(scene); !rigCandidates.empty()) {
    animationHost_.autoBindSceneCharacterRigs(*scene_, rigCandidates);
  }

  if (newEnvironment) {
    environmentData_.reset();
    environmentLightingResources_.emplace(std::move(*newEnvironment));
    ++environmentRevision_;
    activeEnvironment_ = std::move(environment);
  }
  lastDiffuseGiLighting_.reset();
  sceneWantsBloom_ = wantsBloom;
  clearViewportVisibility();
  blackSkyBackground_ = scene.blackSkyBackground();
  if (newSceneGuid) sceneGuid_ = *newSceneGuid;
  ++sceneGeneration_;
  if (diffuseGiMode_ != DiffuseGiMode::Legacy && scene_) {
    // Re-seed reused meshes previously moved into diffuseGiVoxelCache_->meshes when pickGeometryRetained_ is false.
    if (!pickGeometryRetained_ && diffuseGiVoxelCache_ && diffuseGiVoxelCache_->meshes) {
      for (const auto meshId : meshes) {
        if (!pickGeometry_.contains(meshId)) {
          if (const auto it = diffuseGiVoxelCache_->meshes->find(meshId); it != diffuseGiVoxelCache_->meshes->end()) {
            pickGeometry_.emplace(meshId, it->second);
          }
        }
      }
    }
#if defined(__ANDROID__)
    constexpr bool kAndroidMobileGi = true;
#else
    constexpr bool kAndroidMobileGi = false;
#endif
    const bool mobileGiPreset = kAndroidMobileGi || renderPathRequest_ == RenderPath::Forward;
    StaticVoxelSceneCache scrollCache{};
    diffuseGiSurfaceCache_.emplace(detail::buildSceneSurfaceCacheUpload(
        *scene_, pickGeometry_, materialDataMap_, textureDataMap_, sceneGeneration_ + 1U, std::nullopt, &scrollCache,
        ++diffuseGiUploadRevision_, mobileGiPreset));
    if (diffuseGiSurfaceCache_->refusal.empty()) {
      if (pickGeometryRetained_) {
        scrollCache.meshes = std::make_shared<StaticVoxelMeshMap>(pickGeometry_);
      } else {
        scrollCache.meshes = std::make_shared<StaticVoxelMeshMap>(std::move(pickGeometry_));
        pickGeometry_.clear();
      }
      diffuseGiVoxelCache_ = std::make_shared<const StaticVoxelSceneCache>(std::move(scrollCache));
    } else {
      diffuseGiVoxelCache_.reset();
      if (!pickGeometryRetained_) pickGeometry_.clear();
    }
    if (diffuseGiScroller_) {
      diffuseGiScroller_->invalidate(sceneGeneration_ + 1U);
      if (diffuseGiSurfaceCache_ && diffuseGiSurfaceCache_->refusal.empty()) {
        diffuseGiScroller_->seedNearState(*diffuseGiSurfaceCache_);
      }
    }
    hasDiffuseGiRequestedCenter_ = false;
    hasDiffuseGiFarRequestedCenter_ = false;
    hasDiffuseGiFarFieldRequestedCenter_ = false;
    diffuseGiFarUploadRevision_ = 1U;
    diffuseGiFarFieldUploadRevision_ = 1U;
    diffuseGiExtraMeshes_.clear();
    diffuseGiTexColorCache_.clear();
  } else {
    diffuseGiSurfaceCache_.reset();
    diffuseGiVoxelCache_.reset();
    if (diffuseGiScroller_) diffuseGiScroller_->invalidate(sceneGeneration_ + 1U);
    hasDiffuseGiRequestedCenter_ = false;
    hasDiffuseGiFarRequestedCenter_ = false;
    hasDiffuseGiFarFieldRequestedCenter_ = false;
    diffuseGiExtraMeshes_.clear();
    diffuseGiTexColorCache_.clear();
  }
  if (applyId) {
    reloadResult_.emplace(*applyId, Result<std::uint64_t, connection::authoring::ReloadError>::Ok(sceneGeneration_));
    ATLANTIS_LOG_INFO("apply {} applied generation {}", connection::authoring::toString(*applyId), sceneGeneration_);
  }
  if (newSceneGuid) {
    ATLANTIS_LOG_INFO("scene switched to {}: generation {}", asset_system::toString(*newSceneGuid), sceneGeneration_);
  } else {
    ATLANTIS_LOG_INFO("scene reload swapped in: generation {}", sceneGeneration_);
  }
  return R::Ok(sceneGeneration_);
}

bool RuntimeApplication::isPlanarReceiver(const RenderableExtractionInput& input) const {
  return planarReceiver_ && input.entity == planarReceiver_->entity &&
      input.renderable.meshAsset == planarReceiver_->mesh &&
      input.renderable.materialAsset == planarReceiver_->material;
}

renderer::FarFieldLightingInput RuntimeApplication::makeFarFieldLighting(
    const FrameLightingData& lighting, const std::array<float, 36>* irradianceSh) noexcept {
  renderer::FarFieldLightingInput out{};
  if (lighting.directionalLightCount > 0U) {
    const auto& sun = lighting.directionalLights[0];
    const float sx = -sun.direction[0];
    const float sy = -sun.direction[1];
    const float sz = -sun.direction[2];
    const float len = std::sqrt(sx * sx + sy * sy + sz * sz);
    if (len > 1e-6f && sun.intensity > 0.0f) {
      out.hasSun = true;
      out.toSunDirection = {sx / len, sy / len, sz / len};
      out.sunColor = {std::max(sun.color[0], 0.0f), std::max(sun.color[1], 0.0f), std::max(sun.color[2], 0.0f)};
      out.sunIntensity = sun.intensity;
    }
  }
  if (irradianceSh != nullptr) {
    // L0 band spherical harmonic coefficient * Y00 gives hemispherical sky ambient irradiance.
    out.skyAmbientIrradiance = {std::max((*irradianceSh)[0] * 0.282095f, 0.0f),
                                std::max((*irradianceSh)[1] * 0.282095f, 0.0f),
                                std::max((*irradianceSh)[2] * 0.282095f, 0.0f)};
  }
  return out;
}

void RuntimeApplication::pollCompletedDiffuseGiUpload() {
  if (!diffuseGiScroller_) return;
  auto batch = diffuseGiScroller_->pollCompletedBatch(sceneGeneration_ + 1U);
  if (batch.near.has_value()) {
    auto prevFar = (diffuseGiSurfaceCache_ && diffuseGiSurfaceCache_->sceneGeneration == batch.near->sceneGeneration)
                       ? diffuseGiSurfaceCache_->farCascade
                       : nullptr;
    auto prevFarField =
        (diffuseGiSurfaceCache_ && diffuseGiSurfaceCache_->sceneGeneration == batch.near->sceneGeneration)
            ? diffuseGiSurfaceCache_->farField
            : nullptr;
    diffuseGiSurfaceCache_.emplace(std::move(*batch.near));
    hasDiffuseGiRequestedCenter_ = false;
    if (!diffuseGiSurfaceCache_->farCascade ||
        (prevFar && prevFar->uploadRevision > diffuseGiSurfaceCache_->farCascade->uploadRevision)) {
      diffuseGiSurfaceCache_->farCascade = std::move(prevFar);
    }
    if (!diffuseGiSurfaceCache_->farField ||
        (prevFarField && prevFarField->uploadRevision > diffuseGiSurfaceCache_->farField->uploadRevision)) {
      diffuseGiSurfaceCache_->farField = std::move(prevFarField);
    }
  }
  if (batch.far && diffuseGiSurfaceCache_ &&
      batch.far->sceneGeneration == diffuseGiSurfaceCache_->sceneGeneration) {
    if (!diffuseGiSurfaceCache_->farCascade ||
        batch.far->uploadRevision >= diffuseGiSurfaceCache_->farCascade->uploadRevision) {
      diffuseGiSurfaceCache_->farCascade = std::move(batch.far);
    }
    hasDiffuseGiFarRequestedCenter_ = false;
  }
  if (batch.farField && diffuseGiSurfaceCache_ &&
      batch.farField->sceneGeneration == diffuseGiSurfaceCache_->sceneGeneration) {
    if (!diffuseGiSurfaceCache_->farField ||
        batch.farField->uploadRevision >= diffuseGiSurfaceCache_->farField->uploadRevision) {
      diffuseGiSurfaceCache_->farField = std::move(batch.farField);
    }
    hasDiffuseGiFarFieldRequestedCenter_ = false;
  }
}

void RuntimeApplication::syncDynamicDiffuseGi(std::span<const RenderableExtractionInput> renderables,
                                              bool waitForCompletion) {
  if (diffuseGiMode_ == DiffuseGiMode::Legacy || !diffuseGiVoxelCache_ || !diffuseGiSurfaceCache_) return;
  pollCompletedDiffuseGiUpload();

  diffuseGiSyncScratch_.clear();
  if (diffuseGiSyncScratch_.capacity() < renderables.size()) diffuseGiSyncScratch_.reserve(renderables.size());
  for (const auto& r : renderables) {
    StaticVoxelInstance inst{};
    inst.entity = r.entity;
    inst.meshAsset = r.renderable.meshAsset;
    inst.worldMatrix = r.worldMatrix;
    if (r.renderable.materialAsset.has_value()) {
      if (const auto mit = materialDataMap_.find(*r.renderable.materialAsset); mit != materialDataMap_.end()) {
        const auto& m = mit->second;
        if (m.alphaMode == asset_system::MaterialAlphaMode::Blend ||
            m.alphaMode == asset_system::MaterialAlphaMode::Additive) {
          continue;
        }
        auto resolveTexColor = [&](asset_system::AssetId texId) -> std::array<float, 3> {
          if (texId == 0) return {1.0f, 1.0f, 1.0f};
          if (const auto cit = diffuseGiTexColorCache_.find(texId); cit != diffuseGiTexColorCache_.end()) {
            return cit->second;
          }
          std::array<float, 3> c{1.0f, 1.0f, 1.0f};
          if (const auto tit = textureDataMap_.find(texId); tit != textureDataMap_.end()) {
            c = detail::decodeRepresentativeTextureColor(tit->second);
          }
          diffuseGiTexColorCache_.emplace(texId, c);
          return c;
        };
        const auto emissiveTexC = resolveTexColor(m.emissiveTexture);
        const float metal = std::clamp(m.metallicFactor, 0.0f, 1.0f);
        inst.pureMetal = (metal > 0.95f);
        inst.doubleSided = (m.mirrorBackfaceNormal == asset_system::MirrorBackfaceSwitch::On);
        inst.linearAlbedo = detail::resolveRepresentativeMaterialAlbedo(m, textureDataMap_, diffuseGiTexColorCache_);
        inst.linearEmissive = {m.emissiveFactor[0] * emissiveTexC[0], m.emissiveFactor[1] * emissiveTexC[1],
                               m.emissiveFactor[2] * emissiveTexC[2]};
      }
    }
    bool hasRuntimeEmissive = false;
    if (!entityEmissiveOverrides_.empty()) {
      if (const auto oit = entityEmissiveOverrides_.find(r.entity); oit != entityEmissiveOverrides_.end()) {
        inst.linearEmissive = oit->second;
        hasRuntimeEmissive = true;
      }
    }
    if (!hasRuntimeEmissive && r.renderable.emissiveOverride) {
      inst.linearEmissive = r.renderable.emissiveColor;
    }
    diffuseGiSyncScratch_.push_back(inst);
  }

  // Spec 0342 / ADR 0376 D3: inject pure GI Emissive Cards (!affectDirect && affectGi) as synthetic emissive quads
  // so Wave 15A dirty-column incremental voxelization updates Surfel/WorldProbe/Specular GI with zero waitIdle().
  static constexpr asset_system::AssetId kEmissiveCardOneSidedMeshId =
      std::numeric_limits<asset_system::AssetId>::max() - 1ULL;
  static constexpr asset_system::AssetId kEmissiveCardTwoSidedMeshId =
      std::numeric_limits<asset_system::AssetId>::max() - 2ULL;
  bool hasPureEmissiveCard = false;
  for (const auto& al : mergedAreaLightsScratch_) {
    if ((al.flags & kAreaLightFlagAffectDirect) == 0u && (al.flags & kAreaLightFlagAffectGi) != 0u &&
        al.intensity > 0.0f) {
      hasPureEmissiveCard = true;
      break;
    }
  }
  if (hasPureEmissiveCard) {
    auto ensureCardMeshes = [](StaticVoxelMeshMap& map) {
      if (!map.contains(kEmissiveCardOneSidedMeshId)) {
        PickMeshGeometry g1{};
        g1.positions = {{-1.0f, -1.0f, 0.0f}, {1.0f, -1.0f, 0.0f}, {1.0f, 1.0f, 0.0f}, {-1.0f, 1.0f, 0.0f}};
        g1.indices = {0, 1, 2, 0, 2, 3};
        g1.localMin = {-1.0f, -1.0f, 0.0f};
        g1.localMax = {1.0f, 1.0f, 0.0f};
        map.emplace(kEmissiveCardOneSidedMeshId, std::move(g1));
      }
      if (!map.contains(kEmissiveCardTwoSidedMeshId)) {
        PickMeshGeometry g2{};
        g2.positions = {{-1.0f, -1.0f, 0.0f}, {1.0f, -1.0f, 0.0f}, {1.0f, 1.0f, 0.0f}, {-1.0f, 1.0f, 0.0f}};
        g2.indices = {0, 1, 2, 0, 2, 3, 0, 2, 1, 0, 3, 2};
        g2.localMin = {-1.0f, -1.0f, 0.0f};
        g2.localMax = {1.0f, 1.0f, 0.0f};
        map.emplace(kEmissiveCardTwoSidedMeshId, std::move(g2));
      }
    };
    ensureCardMeshes(pickGeometryRetained_ ? pickGeometry_ : diffuseGiExtraMeshes_);
    for (std::size_t ci = 0; ci < mergedAreaLightsScratch_.size(); ++ci) {
      const auto& al = mergedAreaLightsScratch_[ci];
      if ((al.flags & kAreaLightFlagAffectDirect) != 0u || (al.flags & kAreaLightFlagAffectGi) == 0u ||
          al.intensity <= 0.0f) {
        continue;
      }
      const std::array<float, 3> r{al.right[0] * al.halfWidth, al.right[1] * al.halfWidth, al.right[2] * al.halfWidth};
      const std::array<float, 3> u{al.up[0] * al.halfHeight, al.up[1] * al.halfHeight, al.up[2] * al.halfHeight};
      const std::array<float, 3> n{al.right[1] * al.up[2] - al.right[2] * al.up[1],
                                   al.right[2] * al.up[0] - al.right[0] * al.up[2],
                                   al.right[0] * al.up[1] - al.right[1] * al.up[0]};
      StaticVoxelInstance card{};
      card.syntheticKey = (0xFFFFFFFFULL << 32U) | static_cast<std::uint64_t>(ci + 1U);
      card.meshAsset =
          (al.flags & kAreaLightFlagTwoSided) != 0u ? kEmissiveCardTwoSidedMeshId : kEmissiveCardOneSidedMeshId;
      card.worldMatrix = {r[0], r[1], r[2], 0.0f, u[0], u[1], u[2], 0.0f,
                          n[0], n[1], n[2], 0.0f, al.position[0], al.position[1], al.position[2], 1.0f};
      card.linearAlbedo = {0.0f, 0.0f, 0.0f};
      card.linearEmissive = {al.color[0] * al.intensity, al.color[1] * al.intensity, al.color[2] * al.intensity};
      card.isPureGiCard = true;
      diffuseGiSyncScratch_.push_back(card);
    }
  }

  const auto activeCenter = hasDiffuseGiRequestedCenter_ ? diffuseGiRequestedCenter_
                                                         : diffuseGiSurfaceCache_->config.volumeCenter;
  const auto activeHe = diffuseGiSurfaceCache_->config.effectiveHalfExtents();
  const bool farTierEnabled =
      renderer::giQualityProfile(giQualityTier_.value_or(GiQualityTier::High)).farCascadeEnabled;
  const bool hasFar = farTierEnabled && diffuseGiVoxelCache_->hasFarCascade && diffuseGiSurfaceCache_->farCascade != nullptr;
  const std::array<float, 3> farCenter =
      hasFar ? (hasDiffuseGiFarRequestedCenter_ ? diffuseGiFarRequestedCenter_
                                                : diffuseGiSurfaceCache_->farCascade->config.volumeCenter)
             : std::array<float, 3>{0.0f, 0.0f, 0.0f};
  const std::array<float, 3> farHe =
      hasFar ? diffuseGiSurfaceCache_->farCascade->config.effectiveHalfExtents() : std::array<float, 3>{0.0f, 0.0f, 0.0f};
  const float nearVoxelH =
      (2.0f * diffuseGiSurfaceCache_->config.maxHalfExtent()) /
      static_cast<float>(std::max(diffuseGiSurfaceCache_->config.romaResolution, 1U));
  const float nearMoveThreshold = std::clamp(nearVoxelH, 0.08f, 0.25f);
  const StaticVoxelMeshMap* extraMeshes = pickGeometryRetained_ ? &pickGeometry_ : &diffuseGiExtraMeshes_;
  auto synced = detail::syncDynamicVoxelScene(*diffuseGiVoxelCache_, diffuseGiSyncScratch_, activeCenter, activeHe,
                                              hasFar ? &farCenter : nullptr, hasFar ? &farHe : nullptr, extraMeshes,
                                              &diffuseGiSeenScratch_, nearMoveThreshold, 1.0f);
  if (synced.nextCache && (synced.nearDirty || synced.farDirty)) {
    diffuseGiVoxelCache_ = std::move(synced.nextCache);
    if (!diffuseGiScroller_) {
      diffuseGiScroller_ = std::make_shared<detail::AsyncDiffuseGiScroller>();
      diffuseGiScroller_->seedNearState(*diffuseGiSurfaceCache_);
    }
    detail::AsyncDiffuseGiScroller::CascadeRequest req{};
    req.cache = diffuseGiVoxelCache_;
    req.sceneGeneration = sceneGeneration_ + 1U;
    req.updateNear = synced.nearDirty;
    req.nearTargetCenter = activeCenter;
    req.nearSnapCenter = false;
    req.nearGeometryDirty = synced.nearGeometryDirty;
    req.nearMaterialDirty = synced.nearMaterialDirty;
    req.hasNearDirtyBounds = synced.hasNearDirtyBounds;
    req.nearDirtyMin = synced.nearDirtyMin;
    req.nearDirtyMax = synced.nearDirtyMax;
    if (req.updateNear) req.nearUploadRevision = ++diffuseGiUploadRevision_;
    req.updateFar = synced.farDirty;
    req.farTargetCenter = farCenter;
    req.farSnapCenter = false;
    if (req.updateFar) req.farUploadRevision = ++diffuseGiFarUploadRevision_;
    diffuseGiScroller_->requestCascades(std::move(req));
  }
  if (waitForCompletion && diffuseGiScroller_) {
    auto batch = diffuseGiScroller_->waitAndTakeBatch(sceneGeneration_ + 1U);
    if (batch.near.has_value()) {
      auto prevFar = (diffuseGiSurfaceCache_ && diffuseGiSurfaceCache_->sceneGeneration == batch.near->sceneGeneration)
                         ? diffuseGiSurfaceCache_->farCascade
                         : nullptr;
      auto prevFarField =
          (diffuseGiSurfaceCache_ && diffuseGiSurfaceCache_->sceneGeneration == batch.near->sceneGeneration)
              ? diffuseGiSurfaceCache_->farField
              : nullptr;
      diffuseGiSurfaceCache_.emplace(std::move(*batch.near));
      hasDiffuseGiRequestedCenter_ = false;
      if (!diffuseGiSurfaceCache_->farCascade ||
          (prevFar && prevFar->uploadRevision > diffuseGiSurfaceCache_->farCascade->uploadRevision)) {
        diffuseGiSurfaceCache_->farCascade = std::move(prevFar);
      }
      if (!diffuseGiSurfaceCache_->farField ||
          (prevFarField && prevFarField->uploadRevision > diffuseGiSurfaceCache_->farField->uploadRevision)) {
        diffuseGiSurfaceCache_->farField = std::move(prevFarField);
      }
    }
    if (batch.far && diffuseGiSurfaceCache_ &&
        batch.far->sceneGeneration == diffuseGiSurfaceCache_->sceneGeneration) {
      if (!diffuseGiSurfaceCache_->farCascade ||
          batch.far->uploadRevision >= diffuseGiSurfaceCache_->farCascade->uploadRevision) {
        diffuseGiSurfaceCache_->farCascade = std::move(batch.far);
      }
      hasDiffuseGiFarRequestedCenter_ = false;
    }
    if (batch.farField && diffuseGiSurfaceCache_ &&
        batch.farField->sceneGeneration == diffuseGiSurfaceCache_->sceneGeneration) {
      if (!diffuseGiSurfaceCache_->farField ||
          batch.farField->uploadRevision >= diffuseGiSurfaceCache_->farField->uploadRevision) {
        diffuseGiSurfaceCache_->farField = std::move(batch.farField);
      }
      hasDiffuseGiFarFieldRequestedCenter_ = false;
    }
  }
}

void RuntimeApplication::maybeScrollDiffuseGiVolume(const std::array<float, 16>& cameraWorldMatrix,
                                                    bool waitForCompletion) {
  if (diffuseGiMode_ == DiffuseGiMode::Legacy || !diffuseGiVoxelCache_ || !diffuseGiVoxelCache_->scrollable ||
      !diffuseGiSurfaceCache_) {
    return;
  }
  pollCompletedDiffuseGiUpload();

  const auto focus = detail::computeDiffuseGiFocus(cameraWorldMatrix);
  const float spacing = std::max(diffuseGiVoxelCache_->baseConfig.spacing, 0.25f);
  const auto& refCenter = hasDiffuseGiRequestedCenter_ ? diffuseGiRequestedCenter_
                                                       : diffuseGiSurfaceCache_->config.volumeCenter;
  const float threshold = 3.0f * spacing;
  const float dx = focus[0] - refCenter[0];
  const float dy = focus[1] - refCenter[1];
  const float dz = focus[2] - refCenter[2];
  const bool needNear = (dx * dx + dy * dy + dz * dz) >= threshold * threshold;

  bool needFar = false;
  std::array<float, 3> farSnapped{0.0f, 0.0f, 0.0f};
  const bool farTierEnabled =
      renderer::giQualityProfile(giQualityTier_.value_or(GiQualityTier::High)).farCascadeEnabled;
  if (farTierEnabled && diffuseGiVoxelCache_->hasFarCascade && diffuseGiSurfaceCache_->farCascade) {
    const float farSpacing = std::max(diffuseGiVoxelCache_->baseFarConfig.spacing, 1.0f);
    const auto& farRef = hasDiffuseGiFarRequestedCenter_ ? diffuseGiFarRequestedCenter_
                                                         : diffuseGiSurfaceCache_->farCascade->config.volumeCenter;
    const float farThreshold = 2.0f * farSpacing;
    const float fdx = focus[0] - farRef[0];
    const float fdy = focus[1] - farRef[1];
    const float fdz = focus[2] - farRef[2];
    if (fdx * fdx + fdy * fdy + fdz * fdz >= farThreshold * farThreshold) {
      const auto snapFar = [farSpacing](float v) { return std::round(v / farSpacing) * farSpacing; };
      farSnapped = {snapFar(focus[0]), snapFar(focus[1]), snapFar(focus[2])};
      needFar = true;
    }
  }

  bool needFarField = false;
  std::array<float, 2> farFieldFocusXZ{focus[0], focus[2]};
  if (diffuseGiVoxelCache_->farFieldScrollable && diffuseGiSurfaceCache_->farField) {
    const auto& ff = *diffuseGiSurfaceCache_->farField;
    const std::array<float, 2> ffRef =
        hasDiffuseGiFarFieldRequestedCenter_
            ? diffuseGiFarFieldRequestedCenterXZ_
            : std::array<float, 2>{0.5f * (ff.boundsMinXZ[0] + ff.boundsMaxXZ[0]),
                                   0.5f * (ff.boundsMinXZ[1] + ff.boundsMaxXZ[1])};
    const float ffx = focus[0] - ffRef[0];
    const float ffz = focus[2] - ffRef[1];
    if (ffx * ffx + ffz * ffz >= 64.0f * 64.0f) {
      needFarField = true;
    }
  }

  if (needNear || needFar || needFarField) {
    if (!diffuseGiScroller_) diffuseGiScroller_ = std::make_shared<detail::AsyncDiffuseGiScroller>();
    detail::AsyncDiffuseGiScroller::CascadeRequest req{};
    req.cache = diffuseGiVoxelCache_;
    req.sceneGeneration = sceneGeneration_ + 1U;
    req.updateNear = needNear;
    if (needNear) {
      const auto snap = [spacing](float v) { return std::round(v / spacing) * spacing; };
      const std::array<float, 3> snapped{snap(focus[0]), snap(focus[1]), snap(focus[2])};
      diffuseGiRequestedCenter_ = snapped;
      hasDiffuseGiRequestedCenter_ = true;
      req.nearTargetCenter = snapped;
      req.nearSnapCenter = true;
      req.nearUploadRevision = ++diffuseGiUploadRevision_;
    }
    req.updateFar = needFar;
    if (needFar) {
      diffuseGiFarRequestedCenter_ = farSnapped;
      hasDiffuseGiFarRequestedCenter_ = true;
      req.farTargetCenter = farSnapped;
      req.farSnapCenter = true;
      req.farUploadRevision = ++diffuseGiFarUploadRevision_;
    }
    req.updateFarField = needFarField;
    if (needFarField) {
      diffuseGiFarFieldRequestedCenterXZ_ = farFieldFocusXZ;
      hasDiffuseGiFarFieldRequestedCenter_ = true;
      req.farFieldFocusXZ = farFieldFocusXZ;
      req.farFieldUploadRevision = ++diffuseGiFarFieldUploadRevision_;
    }
    diffuseGiScroller_->requestCascades(std::move(req));
  }
  if (waitForCompletion && diffuseGiScroller_) {
    auto batch = diffuseGiScroller_->waitAndTakeBatch(sceneGeneration_ + 1U);
    if (batch.near.has_value()) {
      auto prevFar = (diffuseGiSurfaceCache_ && diffuseGiSurfaceCache_->sceneGeneration == batch.near->sceneGeneration)
                         ? diffuseGiSurfaceCache_->farCascade
                         : nullptr;
      auto prevFarField =
          (diffuseGiSurfaceCache_ && diffuseGiSurfaceCache_->sceneGeneration == batch.near->sceneGeneration)
              ? diffuseGiSurfaceCache_->farField
              : nullptr;
      diffuseGiSurfaceCache_.emplace(std::move(*batch.near));
      hasDiffuseGiRequestedCenter_ = false;
      if (!diffuseGiSurfaceCache_->farCascade ||
          (prevFar && prevFar->uploadRevision > diffuseGiSurfaceCache_->farCascade->uploadRevision)) {
        diffuseGiSurfaceCache_->farCascade = std::move(prevFar);
      }
      if (!diffuseGiSurfaceCache_->farField ||
          (prevFarField && prevFarField->uploadRevision > diffuseGiSurfaceCache_->farField->uploadRevision)) {
        diffuseGiSurfaceCache_->farField = std::move(prevFarField);
      }
    }
    if (batch.far && diffuseGiSurfaceCache_ &&
        batch.far->sceneGeneration == diffuseGiSurfaceCache_->sceneGeneration) {
      if (!diffuseGiSurfaceCache_->farCascade ||
          batch.far->uploadRevision >= diffuseGiSurfaceCache_->farCascade->uploadRevision) {
        diffuseGiSurfaceCache_->farCascade = std::move(batch.far);
      }
      hasDiffuseGiFarRequestedCenter_ = false;
    }
    if (batch.farField && diffuseGiSurfaceCache_ &&
        batch.farField->sceneGeneration == diffuseGiSurfaceCache_->sceneGeneration) {
      if (!diffuseGiSurfaceCache_->farField ||
          batch.farField->uploadRevision >= diffuseGiSurfaceCache_->farField->uploadRevision) {
        diffuseGiSurfaceCache_->farField = std::move(batch.farField);
      }
      hasDiffuseGiFarFieldRequestedCenter_ = false;
    }
  }
}

renderer::ViewCameraState RuntimeApplication::toRendererCameraState(
    const CameraMatrices& camera, const Mat4& worldMatrix, const CameraWorldPositionData& position) noexcept {
  return {camera.view, camera.projection, worldMatrix, {position.x, position.y, position.z}};
}

renderer::ViewEffectsSettings RuntimeApplication::toRendererEffects(
    const world::Camera& camera, const rhi::SampledTexture* lookLutTexture, bool blackSkyBackground,
    DiffuseGiMode diffuseGiMode, SpecularGiMode specularGiMode,
    const renderer::ViewContactShadowSettings& contactShadows, GiQualityTier giQualityTier) noexcept {
  return {
      .exposureCompensationEv = camera.exposureCompensationEv,
      .bloom = {camera.bloom.strength, camera.bloom.threshold},
      .shadowGrade = {camera.shadowGrade.strength, camera.shadowGrade.lower, camera.shadowGrade.upper},
      .ambientOcclusion = camera.ambientOcclusion,
      .ambientOcclusionParams = {camera.ambientOcclusionParams.intensity, camera.ambientOcclusionParams.radius,
                                 camera.ambientOcclusionParams.maxRadiusPixels},
      .temporalAntialiasing = camera.temporalAntialiasing,
      .screenSpaceDiffuseGi = camera.screenSpaceDiffuseGi,
      .diffuseGiMode = diffuseGiMode,
      .specularGiMode = specularGiMode,
      .giQualityTier = giQualityTier,
      .depthOfField = {camera.depthOfField.active(), camera.depthOfField.focusDistance,
                       camera.depthOfField.farTransition, camera.depthOfField.farBlurRadius},
      .lookLutStrength = camera.lookLutStrength,
      .lookLutTexture = lookLutTexture,
      .blackSkyBackground = blackSkyBackground,
      .lens = {camera.lens.vignetteIntensity, camera.lens.vignetteSmoothness, camera.lens.vignetteRoundness,
               camera.lens.vignetteRounded == world::VignetteRoundedSwitch::On,
               camera.lens.chromaticAberrationIntensity},
      .contactShadows = contactShadows,
  };
}

renderer::PlanarSurface RuntimeApplication::toRendererPlanarSurface(const PlanarSurface& surface) noexcept {
  return {
      .triangle = {{{surface.triangle[0].x, surface.triangle[0].y, surface.triangle[0].z},
                    {surface.triangle[1].x, surface.triangle[1].y, surface.triangle[1].z},
                    {surface.triangle[2].x, surface.triangle[2].y, surface.triangle[2].z}}},
      .minimum = {surface.minimum.x, surface.minimum.y, surface.minimum.z},
      .maximum = {surface.maximum.x, surface.maximum.y, surface.maximum.z},
  };
}

std::optional<renderer::ViewLocalShadowLight> RuntimeApplication::toRendererLocalShadowLight(
    const FrameLightingData& lighting) noexcept {
  if (!lighting.localShadowPointSlot) return std::nullopt;
  const auto& point = lighting.pointLights[lighting.localShadowPointSlot - 1];
  return renderer::ViewLocalShadowLight{{point.position[0], point.position[1], point.position[2]}, point.range};
}

renderer::PlanarReflectionInput RuntimeApplication::writePlanarReflection(
    renderer::PlanarResources& resources, const renderer::PlanarView& view, rhi::Buffer& mainCamera) {
  auto* reflected = static_cast<std::byte*>(resources.reflectedCamera->mappedData());
  auto* receiver = static_cast<std::byte*>(resources.receiverCamera->mappedData());
  std::memcpy(reflected, mainCamera.mappedData(), kCameraUniformBufferSizeBytes);
  std::memcpy(receiver, mainCamera.mappedData(), kCameraUniformBufferSizeBytes);
  std::memcpy(receiver + kCameraUniformBufferSizeBytes, view.screenToUv.data(), sizeof(view.screenToUv));
  const CameraMatrices reflectedMatrices{view.view, view.projection};
  std::memcpy(reflected, &reflectedMatrices, sizeof(reflectedMatrices));
  const CameraWorldPositionData reflectedPosition{view.position[0], view.position[1], view.position[2], 0.0f};
  std::memcpy(reflected + kCameraUniformWorldPositionOffsetBytes, &reflectedPosition, sizeof(reflectedPosition));
  auto& lights = *reinterpret_cast<FrameLightingData*>(reflected + kCameraUniformLightingOffsetBytes);
  lights.localShadowPointSlot = 0;
  // Oblique clipping changes z, and the aperture makes the projection off-axis.
  // Use the valid main-view depth slicing with conservative masks for the reflected view.
  const auto active = std::remove_if(lights.pointLights, lights.pointLights + lights.pointLightCount,
                                     [](const auto& point) { return point.intensity <= 0.0f; });
  lights.pointLightCount = static_cast<std::uint32_t>(active - lights.pointLights);
  CameraMatrices mainMatrices;
  std::memcpy(&mainMatrices, mainCamera.mappedData(), sizeof(mainMatrices));
  const auto clusters = allLightsClusterLightData(lights, mainMatrices);
  std::memcpy(reflected + kCameraUniformClusterOffsetBytes, &clusters, sizeof(clusters));
  const FogData fog{};
  std::memcpy(reflected + kCameraUniformFogOffsetBytes, &fog, sizeof(fog));
  ATL_PROFILE_ADD("uniform_write_bytes", 2 * kCameraUniformBufferSizeBytes + sizeof(view.screenToUv));
  return renderer::SceneRenderPipeline::buildPlanarReflectionInput(resources);
}

namespace {
std::uint64_t temporalContent(std::span<const renderer::DrawItem> draws, const FrameLightingData& lights,
                              const LocalLightSpotData& spots, float shadowOffset, float shadowWidth,
                              float shadowCascadeDistance, const FogData& fog,
                              const std::vector<renderer::AreaLightGpu>* areaLights = nullptr,
                              const renderer::ViewVolumetricFogSettings* volumetricFog = nullptr,
                              const SkyAtmosphereData* skyAtmosphere = nullptr,
                              const SurfaceRealismSettings* surfaceRealism = nullptr) {
  std::uint64_t digest = 14695981039346656037ULL;
  const auto mix = [&](std::uint64_t value) { digest = (digest ^ value) * 1099511628211ULL; };
  for (const auto& draw : draws) {
    mix(reinterpret_cast<std::uintptr_t>(draw.mesh));
    mix(reinterpret_cast<std::uintptr_t>(draw.material));
    for (const float value : draw.objectToWorld) mix(std::bit_cast<std::uint32_t>(value));
    if (draw.skinBuffer != nullptr) {
      mix(reinterpret_cast<std::uintptr_t>(draw.skinBuffer));
      mix(draw.skinJointPaletteOffset);
    }
    if (draw.hasEmissiveOverride) {
      mix(1ULL);
      for (const float value : draw.emissiveOverride) mix(std::bit_cast<std::uint32_t>(value));
    }
  }
  for (const auto byte : std::as_bytes(std::span(&lights, 1))) mix(std::to_integer<unsigned>(byte));
  for (std::uint32_t i = 0; i < std::min(lights.pointLightCount, kMaxPointLights); ++i) {
    for (const auto byte : std::as_bytes(std::span(&spots.spotCones[i], 1))) mix(std::to_integer<unsigned>(byte));
  }
  for (const auto byte : std::as_bytes(std::span(&fog, 1))) mix(std::to_integer<unsigned>(byte));
  if (areaLights != nullptr) {
    for (const auto& al : *areaLights) {
      const auto* bytes = reinterpret_cast<const std::uint8_t*>(&al);
      for (std::size_t i = 0; i < sizeof(al); ++i) mix(bytes[i]);
    }
  }
  if (volumetricFog != nullptr && volumetricFog->active()) {
    // Mix active Froxel fog params so TAA resets on live volumetric setting edits; inactive preserves exact Off digest.
    mix(0x564F4C46ULL);
    mix(std::bit_cast<std::uint32_t>(volumetricFog->density));
    mix(std::bit_cast<std::uint32_t>(volumetricFog->anisotropy));
    for (const float c : volumetricFog->albedoRgb) mix(std::bit_cast<std::uint32_t>(c));
    mix(std::bit_cast<std::uint32_t>(volumetricFog->extinctionScale));
    mix(std::bit_cast<std::uint32_t>(volumetricFog->heightBase));
    mix(std::bit_cast<std::uint32_t>(volumetricFog->heightFalloff));
    mix(std::bit_cast<std::uint32_t>(volumetricFog->maxDistance));
    mix(std::bit_cast<std::uint32_t>(volumetricFog->giContribution));
    mix(std::bit_cast<std::uint32_t>(volumetricFog->sunScatteringScale));
    mix(std::bit_cast<std::uint32_t>(volumetricFog->localLightScatteringScale));
    mix(std::bit_cast<std::uint32_t>(volumetricFog->temporalBlend));
    mix(std::bit_cast<std::uint32_t>(volumetricFog->affectSky));
    for (const float c : volumetricFog->ambientEmissionRgb) mix(std::bit_cast<std::uint32_t>(c));
  }
  if (skyAtmosphere != nullptr &&
      (skyAtmosphere->skyParams0[0] > 0.5f ||
       (skyAtmosphere->cloudParams0[1] > 0.0f && skyAtmosphere->cloudParams0[0] > 0.0f))) {
    // Mix static sky/cloud parameters (excluding animated wind drift XZ) so discrete weather edits reset TAA.
    mix(0x534B5941ULL);
    for (const float v : skyAtmosphere->skyParams0) mix(std::bit_cast<std::uint32_t>(v));
    for (const float v : skyAtmosphere->skyParams1) mix(std::bit_cast<std::uint32_t>(v));
    for (const float v : skyAtmosphere->skyParams2) mix(std::bit_cast<std::uint32_t>(v));
    for (const float v : skyAtmosphere->skyParams3) mix(std::bit_cast<std::uint32_t>(v));
    for (const float v : skyAtmosphere->skyParams4) mix(std::bit_cast<std::uint32_t>(v));
    for (const float v : skyAtmosphere->cloudParams0) mix(std::bit_cast<std::uint32_t>(v));
    mix(std::bit_cast<std::uint32_t>(skyAtmosphere->cloudParams1[2]));
  }
  if (surfaceRealism != nullptr && surfaceRealism->active()) {
    // Mix active surface realism params so live toggles reset TAA while Off keeps exact legacy digest.
    mix(0x53524541ULL);
    mix(std::bit_cast<std::uint32_t>(surfaceRealism->shadowSoftnessTan));
    mix(std::bit_cast<std::uint32_t>(surfaceRealism->shadowMaxPenumbraTexels));
    mix(std::bit_cast<std::uint32_t>(surfaceRealism->foliageTranslucency));
    mix(std::bit_cast<std::uint32_t>(surfaceRealism->waterRainIntensity));
  }
  mix(std::bit_cast<std::uint32_t>(shadowOffset));
  mix(std::bit_cast<std::uint32_t>(shadowWidth));
  mix(std::bit_cast<std::uint32_t>(shadowCascadeDistance));
  return digest;
}
}  // namespace

renderer::DiffuseGiLightingChange RuntimeApplication::trackDiffuseGiLightingChange(
    const FrameLightingData& lighting, const LocalLightSpotData& spots, bool hasSky) noexcept {
  if (diffuseGiMode_ == DiffuseGiMode::Legacy && specularGiMode_ == SpecularGiMode::Off) {
    return renderer::DiffuseGiLightingChange::None;
  }
  renderer::DiffuseGiLightingSnapshot curr{};
  curr.hasSky = hasSky;
  curr.environmentRevision = environmentRevision_;
  curr.localShadowPointSlot = lighting.localShadowPointSlot;
  curr.directionalCount =
      std::min<std::uint32_t>(lighting.directionalLightCount, static_cast<std::uint32_t>(std::size(lighting.directionalLights)));
  if (curr.directionalCount > 0U) {
    const auto& sun = lighting.directionalLights[0];
    curr.sunDirection = {sun.direction[0], sun.direction[1], sun.direction[2]};
    curr.sunColor = {sun.color[0], sun.color[1], sun.color[2]};
    curr.sunIntensity = sun.intensity;
  }
  curr.localLightCount = std::min(lighting.pointLightCount, kMaxPointLights);
  for (std::uint32_t i = 0; i < curr.localLightCount; ++i) {
    const auto& pt = lighting.pointLights[i];
    const auto& sp = spots.spotCones[i];
    curr.localLights[i] = renderer::DiffuseGiLocalLightSample{
        .position = {pt.position[0], pt.position[1], pt.position[2]},
        .range = pt.range,
        .color = {pt.color[0], pt.color[1], pt.color[2]},
        .intensity = pt.intensity,
        .spotDirection = {sp.direction[0], sp.direction[1], sp.direction[2]},
        .packedSpotCones = sp.packedCones,
    };
  }
  curr.areaLightCount = static_cast<std::uint32_t>(areaLightGpuScratch_.size());
  std::uint64_t areaHash = 14695981039346656037ULL;
  for (const auto& al : areaLightGpuScratch_) {
    for (const auto byte : std::as_bytes(std::span(&al, 1))) {
      areaHash = (areaHash ^ static_cast<std::uint64_t>(std::to_integer<unsigned>(byte))) * 1099511628211ULL;
    }
  }
  curr.areaLightDigest = curr.areaLightCount > 0U ? areaHash : 0ULL;
  if (!lastDiffuseGiLighting_.has_value()) {
    lastDiffuseGiLighting_ = curr;
    return renderer::DiffuseGiLightingChange::None;
  }
  const auto change = renderer::classifyDiffuseGiLightingChange(*lastDiffuseGiLighting_, curr);
  lastDiffuseGiLighting_ = curr;
  return change;
}

std::unique_ptr<rhi::SampledTexture> RuntimeApplication::uploadLookLut(asset_system::AssetId id) {
  const auto catalog = asset_system::loadAssetCatalog(assetCatalogPath_);
  const auto* record = catalog.isOk() ? catalog.value().find(id) : nullptr;
  if (!record || record->type != asset_system::CatalogAssetType::Texture) return nullptr;
  const auto texture = asset_system::loadTextureAsset(record->artifact, record->metadata);
  if (texture.isErr() || texture.value().layout != asset_system::TextureDataLayout::LookLutRgba16Float)
    return nullptr;

  auto target = device_->createOffscreenTarget({.extent = {1, 1}, .debugName = ATL_DEBUG_NAME("look_lut_upload")});
  if (target.isErr()) return nullptr;
  auto attachment = target.value()->acquireTarget();
  auto commands = device_->createCommandList();
  if (attachment.isErr() || commands.isErr()) return nullptr;
  auto upload = recordLookLutUpload(*device_, *commands.value(), id, texture.value());
  if (upload.isErr()) return nullptr;

  const auto submitted = device_->submit(std::move(commands.value()), *attachment.value());
  if (submitted.isErr()) {
    if (submitted.error() == rhi::SubmitError::DeviceLost) lifecycle_.markFailed();
    return nullptr;
  }
  if (device_->waitIdle().isErr()) {
    incompleteLookLutUpload_.emplace(std::move(upload.value().newSampledTexture),
                                     std::move(*upload.value().stagingBuffer), std::move(target.value()),
                                     std::move(attachment.value()));
    lifecycle_.markFailed();
    return nullptr;
  }
  return std::move(upload.value().newSampledTexture);
}

const rhi::SampledTexture* RuntimeApplication::resolveLookLutTexture(const world::Camera& camera) {
  const auto wanted = camera.lookLutStrength > 0.0f ? camera.lookLutAsset : asset_system::AssetId{};
  if (!wanted && !requestedLookLut_) return nullptr;
  if (wanted != requestedLookLut_) {
    requestedLookLut_ = wanted;
    if (lookLutTexture_ && device_->waitIdle().isErr()) {
      lifecycle_.markFailed();
      return nullptr;
    }
    // Keep the previous table alive until its last submission retires. During a
    // successful switch only the old and new tables can be resident.
    auto next = wanted ? uploadLookLut(wanted) : nullptr;
    lookLutTexture_ = std::move(next);
    if (wanted && !lookLutTexture_)
      ATLANTIS_LOG_WARN("Camera look LUT {} unavailable; using the legacy output transform",
                        asset_system::toHexString(wanted));
  }
  return lookLutTexture_.get();
}

std::optional<renderer::LookLutOutput> RuntimeApplication::prepareLookLutOutput(
    rhi::Format format, const world::Camera& camera) {
  const auto* texture = resolveLookLutTexture(camera);
  if (!texture || !renderPipeline_) return std::nullopt;
  return renderPipeline_->prepareLookLutOutput(format, *texture, camera.lookLutStrength,
                                               camera.shadowGrade.active(), camera.lens.active());
}

void RuntimeApplication::applyPendingWorldCommands() {
  if (worldAccess_.has_value() && !commandsHeld_) (void)worldAccess_->applyPending();
}

void RuntimeApplication::setPreferredPresentMode(atlantis::rhi::PresentMode mode) {
  preferredPresentMode_ = mode;
  if (presentation_) {
    presentation_->setPreferredPresentMode(mode);
  } else {
    lastRenderStats_.activePresentMode = mode;
  }
}

atlantis::rhi::PresentMode RuntimeApplication::activePresentMode() const noexcept {
  if (presentation_) return presentation_->metadata().presentMode;
  return preferredPresentMode_;
}

void RuntimeApplication::setFrameGpuTimingEnabled(bool enabled) noexcept {
  if (device_) device_->setFrameGpuTimingEnabled(enabled);
}

RenderFrameStats RuntimeApplication::lastRenderStats() const noexcept {
  RenderFrameStats snapshot = lastRenderStats_;
  snapshot.activePresentMode = activePresentMode();
  if (device_) {
    snapshot.gpuTimingSupported = device_->supportsFrameGpuTiming();
    if (const auto gpuMs = device_->lastCompletedGpuFrameMs(); gpuMs.has_value()) {
      snapshot.gpuTimingValid = true;
      snapshot.gpuFrameMs = static_cast<float>(*gpuMs);
    } else {
      snapshot.gpuTimingValid = false;
      snapshot.gpuFrameMs = 0.0f;
    }
  }
  return snapshot;
}

void RuntimeApplication::runFrame() {
  ATLANTIS_CHECK_MSG(shouldContinue(), "runFrame() called while !shouldContinue()");
  const auto frameStartTime = std::chrono::steady_clock::now();
  ATL_PROFILE_FRAME();

  // Spec 0052 / ADR-0103 D7 (Plan 0052 P9, J6): commands clients submitted
  // between frames apply here, first -- on the frame thread, before anything
  // reads the world -- so this frame and every later one see them. Nothing
  // pending, nothing changes. Refusals stay queued for the client's
  // drainFailures().
  ATL_PROFILE_SCOPE_NAMED(worldZone, "World");
  if (worldAccess_.has_value() && !commandsHeld_) (void)worldAccess_->applyPending();
  ATL_PROFILE_SCOPE_END(worldZone);
  // Plan 0065 P4 (ADR-0131 D4, Accepted Amendment 2026-10-23): the scene
  // reload swap point -- after the old World's pending commands, before
  // anything this frame reads the World, and held with them by a pause.
  if (pendingSceneReload_.has_value() && !commandsHeld_) performPendingSceneReload();
  ATL_PROFILE_SCOPE_NAMED(runtimeZone1, "Runtime");

  for (const auto& event : platform::processEvents()) {
    if (overlay_) overlay_->onPlatformEvent(event);
    if (platformEventObserver_ != nullptr) platformEventObserver_(event, platformEventUserData_);
    if (const auto* created = std::get_if<platform::SurfaceCreated>(&event)) {
      if (headlessMode_) continue;
      if (presentation_) {
        ATLANTIS_LOG_ERROR("SurfaceCreated observed while a Presentation already exists");
        lifecycle_.markFailed();
        continue;
      }
      auto presentationResult =
          atlantis::vulkan_backend::createPresentation(*device_, created->handle, preferredPresentMode_);
      if (presentationResult.isErr()) {
        ATLANTIS_LOG_ERROR("createPresentation() failed");
        lifecycle_.markFailed();
        continue;
      }
      presentation_ = std::move(presentationResult.value());
      windowHandle_ = created->handle;  // Spec 0064 / ADR-0126 D3: for the session file
      ATLANTIS_LOG_INFO("Presentation created");
    } else if (const auto* resize = std::get_if<platform::WindowResize>(&event)) {
      if (presentation_) {
        const Extent2D framebufferExtent{resize->framebuffer.width, resize->framebuffer.height};
        presentation_->notifyResized(framebufferExtent);
      }
    } else if (std::holds_alternative<platform::WindowCloseRequested>(event)) {
      closeRequested_ = true;
    } else if (std::holds_alternative<platform::SurfaceDestroyed>(event)) {
      if (presentation_) {
        // Plan 0034 Milestone 6 (human-directed, disclosed deviation --
        // runtime_host internals, per Plan 0034's own not-touched list;
        // real on-device finding, Android pause/resume): per ADR-0013's
        // own "SurfaceDestroyed is not a resize" rule, this event is a
        // normal, expected part of Android's Activity lifecycle (e.g.
        // backgrounding then foregrounding the app) -- not the
        // catastrophic condition it represents on Windows, which never
        // synthesizes a second SurfaceCreated/SurfaceDestroyed pair
        // after the first (Spec 0002's own Ownership and Lifetime
        // table), so this branch's prior markFailed() was a real,
        // Windows-shaped assumption baked into shared runtime_host code
        // -- exactly the class of latent gap ADR-0080's own "stop-and-
        // escalate finding" clause anticipated.
        //
        // Tears down only Presentation -- the one lifetime ADR-0013
        // ties to native window lifetime. device_ and every GPU
        // resource this class owns (meshes, materials, buffers,
        // pipelines) are NOT tied to native window lifetime and stay
        // alive untouched, per Spec 0002's own "a future RHI Device may
        // outlive Android surface destroy/recreate cycles." No new
        // lifecycle_ transition -- remaining in Running (never Failed)
        // is itself the fix: the existing "!presentation_" guard
        // immediately below this loop already treats a null
        // presentation_ as "nothing to draw this frame" (the idle
        // state this event now enters), and the existing
        // SurfaceCreated branch above already rebuilds a fresh
        // Presentation from whatever handle the next SurfaceCreated
        // event carries, resuming the frame loop automatically -- both
        // paths were already correct; only this branch's own
        // markFailed() call was the bug.
        //
        // waitIdle() first: presentation_'s own swapchain images may
        // still be referenced by an in-flight submission from a
        // previous frame; destroying them while that submission is
        // still outstanding would be exactly the hazard this same
        // waitIdle() call already guards against elsewhere in this
        // file (shutdown(), the post-realization-submit() path) -- not
        // a new capability, the same existing, already-tested pattern.
        auto waitResult = device_->waitIdle();
        if (waitResult.isErr()) {
          ATLANTIS_LOG_ERROR("waitIdle() failed while tearing down Presentation for SurfaceDestroyed");
          lifecycle_.markFailed();
        } else {
          presentation_.reset();
        }
      }
    } else if (std::holds_alternative<platform::ApplicationPause>(event)) {
      audioHost_.setPaused(true);
    } else if (std::holds_alternative<platform::ApplicationResume>(event)) {
      audioHost_.setPaused(false);
    }
    // Quit / FocusGained / FocusLost / TouchChanged: observed via platformEventObserver_.
  }

  if ((!presentation_ && !headlessOffscreen_) || closeRequested_ ||
      lifecycle_.state() == RuntimeLifecycleState::Failed) {
    return;
  }

  ATL_PROFILE_SCOPE_NAMED(acquireZone, "Acquire");
  const auto acquireStartTime = std::chrono::steady_clock::now();
  std::unique_ptr<atlantis::rhi::RenderTarget> target;
  atlantis::rhi::Format currentFormat = headlessColorFormat_;
  if (headlessOffscreen_) {
    // Mirror acquireNextTarget()'s Step 0 drain before rewriting host-visible frame uniforms (ADR 0361 D4).
    if (auto drainResult = device_->waitIdle(); drainResult.isErr()) {
      liveView_.temporal.valid = false;
      ATLANTIS_LOG_ERROR("headless frame drain waitIdle() failed");
      lifecycle_.markFailed();
      return;
    }
    auto acquireResult = headlessOffscreen_->acquireTarget();
    if (acquireResult.isErr()) {
      liveView_.temporal.valid = false;
      ATLANTIS_LOG_ERROR("headlessOffscreen_->acquireTarget() failed");
      lifecycle_.markFailed();
      return;
    }
    target = std::move(acquireResult.value());
  } else {
    auto acquireResult = presentation_->acquireNextTarget();
    if (acquireResult.isErr()) {
      liveView_.temporal.valid = false;
      ATLANTIS_LOG_ERROR("acquireNextTarget() failed");
      static_cast<void>(classifyPresentationError(acquireResult.error()));  // classification result: always Unrecoverable
      lifecycle_.markFailed();
      return;
    }
    if (acquireResult.value() == nullptr) {
      liveView_.temporal.valid = false;
      return;  // zero extent, or an internally-deferred out-of-date swapchain
    }
    target = std::move(acquireResult.value());
    currentFormat = presentation_->metadata().format;
  }
  const auto acquireEndTime = std::chrono::steady_clock::now();
  ATL_PROFILE_SCOPE_END(acquireZone);
  std::optional<std::unique_ptr<atlantis::rhi::Pipeline>> pendingOutputTransformPipeline;
  bool formatRebuildFailedThisFrame = false;
  if (!lastSeenFormat_.has_value() || currentFormat != *lastSeenFormat_) {
    auto candidate = renderPipeline_->createOutputTransformPipeline(currentFormat);
    if (!candidate) {
      ATLANTIS_LOG_ERROR(
          "createPipeline() (output-transform) failed during format-change rebuild -- keeping the existing "
          "outputTransform*Pipeline_ and retrying next frame");
      formatRebuildFailedThisFrame = true;
    } else {
      pendingOutputTransformPipeline = std::move(candidate);
    }
  }

  const Extent2D currentExtent = overlay_ ? overlayViewportExtent() : target->extent();
#ifdef ATLANTIS_DEFERRED_FRAME
  constexpr bool kEnableDeferredPath = true;
#else
  constexpr bool kEnableDeferredPath = false;
#endif
  renderPipeline_->ensureLiveAttachments(liveView_, currentExtent, sceneWantsBloom_, renderPathRequest_,
                                         kEnableDeferredPath);

  atlantis::rhi::Pipeline* effectiveOutputTransformPipeline =
      pendingOutputTransformPipeline.has_value()
          ? pendingOutputTransformPipeline->get()
          : (!formatRebuildFailedThisFrame && lastSeenFormat_.has_value()
                 ? renderPipeline_->outputTransformPipelineFor(*lastSeenFormat_)
                 : nullptr);

  if (!fallbackMaterial_ || !effectiveOutputTransformPipeline || !liveView_.depthTexture ||
      !liveView_.hdrColorTarget) {
    return;  // nothing valid to draw yet -- target dropped via RAII, no leaked GPU state
  }

  // Plan 0014 Section D8: scene-driven extraction replaces the prior
  // fixed single-cube camera write + DrawItem build. Plan 0015 Section
  // D10: scene_ is guaranteed populated here -- runFrame() is only ever
  // called once RuntimeApplication has reached Running, which only
  // happens after initializeSteps() step (g) has already published it.
  // Spec 0051 (ADR-0102 D6, Plan 0051 P4): the frame reads only the baked
  // scene, through the collect*() functions the image-regression fixtures
  // share (ruling Q7 V3). There is no transform pass: the hierarchy was
  // resolved at bake time (ruling Q2 H1).
  ATL_PROFILE_SCOPE_END(runtimeZone1);
  ATL_PROFILE_SCOPE_NAMED(extractionZone1, "RenderExtraction");
  const std::optional<ActiveCameraInput> activeCamera = collectActiveCamera(*scene_);
  if (!activeCamera.has_value()) {
    // Every scene this Plan's own decodeScene()/ValidatedSceneData
    // pipeline accepts either has no active camera declared at all (an
    // authoring-time choice, not reachable for the one real scene this
    // Plan ships, D11) or one whose Camera presence is already
    // guaranteed by cook/decode-time validation (D4/D6) -- reaching
    // this path for a scene that DID declare one indicates a genuine
    // construction bug, the same "should never happen in correct
    // operation" category Spec 0013 already established for a second
    // SurfaceCreated/an unexpected SurfaceDestroyed.
    ATLANTIS_LOG_ERROR("runFrame(): the baked scene has no active camera");
    lifecycle_.markFailed();
    return;
  }
  activeCameraEntity_ = scene_->activeCamera;  // cached for logging only; scene_ is the source of truth

  if (playtest_ && playtest_->status.generation != sceneGeneration_) invalidatePlaytest();
  const auto playtestFrame = playtestPresentation_.pending();
  const bool gameView = playtest_ && playtest_->status.phase != connection::PlaytestPhase::Stopping;
  unsigned temporalSource = 0;
  ActiveCameraInput frameCamera = (overlay_ || controlCamera_)
      ? viewportFrameCamera(*activeCamera, &temporalSource) : *activeCamera;
  if (gameView) {
    temporalSource = 3;
    const auto& pose = playtest_->pose;
    frameCamera = *activeCamera;
    frameCamera.worldMatrix = pose.worldMatrix;
    frameCamera.camera.fovYRadians = pose.fovYRadians;
    frameCamera.camera.nearZ = pose.nearZ;
    frameCamera.camera.farZ = pose.farZ;
  }
  const Mat4& cameraWorldMatrix = frameCamera.worldMatrix;
#ifdef ATLANTIS_OPAQUE_PROBE
  auto cameraComponent = frameCamera.camera;
  cameraComponent.bloom = {};
  cameraComponent.shadowGrade = {};
  cameraComponent.lookLutAsset = {};
  cameraComponent.lookLutStrength = 0.0f;
  cameraComponent.ambientOcclusion = false;
  cameraComponent.screenSpaceDiffuseGi = false;
  cameraComponent.temporalAntialiasing = false;
  cameraComponent.depthOfField = {};
#else
  const atlantis::world::Camera cameraComponent = frameCamera.camera;
#endif

  const float aspect =
      currentExtent.height != 0 ? static_cast<float>(currentExtent.width) / static_cast<float>(currentExtent.height)
                                 : 1.0f;
  const auto extractionResult = extractCameraMatrices(cameraWorldMatrix, cameraComponent.fovYRadians,
                                                        cameraComponent.nearZ, cameraComponent.farZ, aspect);
  if (extractionResult.isErr()) {
    // This Plan's own fixed camera Transform/Camera values (D9) are
    // chosen to never be degenerate -- reaching this path is likewise an
    // unrecoverable construction-bug indicator, not a per-frame
    // condition to retry.
    ATLANTIS_LOG_ERROR("runFrame(): extractCameraMatrices() failed");
    lifecycle_.markFailed();
    return;
  }

  auto* cameraData = static_cast<float*>(cameraBuffer_->mappedData());
  for (std::size_t i = 0; i < 16; ++i) cameraData[i] = extractionResult.value().view[i];
  for (std::size_t i = 0; i < 16; ++i) cameraData[16 + i] = extractionResult.value().projection[i];

  // Plan 0022 Section M1 (Spec 0022's own corrected design): every
  // successful frame re-extracts and publishes the complete, current
  // FrameLightingData from World's live state -- not a one-time
  // snapshot. Safe at this exact point without any new synchronization
  // primitive because it is the same, already-safe write point the
  // Camera write immediately above already occupies, downstream of
  // VulkanPresentation::acquireNextTarget()'s own pre-existing Step 0
  // drain (vulkan_presentation.cpp) -- see Spec 0022's own "Corrected Motivation"/"Corrected
  // Design" sections for the full evidence. Spec 0051 (Spec 0022's
  // Correction 2026-10-06): Light and WorldMatrix component edits and Light
  // entity creation/removal on the baked scene are reflected here on the
  // next successful frame reaching this point -- collectLights() is a live,
  // uncached query; local-Transform and parent edits are not (the baked
  // world has no hierarchy).
  const std::vector<LightExtractionInput> lightInputs =
      inactiveEntities_.empty()
          ? collectLights(*scene_, localShadowLight_)
          : collectLights(*scene_, localShadowLight_, [this](auto entity) { return !isEntityInactive(entity); });
  float shadowDepthOffset = 0.0f;
  float shadowWidth = 16.0f;
  float shadowCascadeDistance = 0.0f;
  const auto lightingResult =
      extractFrameLightingData(lightInputs, &shadowDepthOffset, &shadowWidth, &shadowCascadeDistance);
  if (lightingResult.isErr()) {
    // extractFrameLightingData()'s own two real failure modes are not
    // the same kind of thing, precisely: (1) Err(DegenerateLightDirection)
    // -- what this branch actually handles -- is a genuine Result-based
    // return; the function builds its own complete, local
    // FrameLightingData value and returns it by value only on the Ok
    // path, so reaching this branch never touches cameraData, and no
    // mapped byte is ever partially overwritten. (2) too many lights of
    // one kind is a categorically different, fail-fast
    // ATLANTIS_CHECK_MSG abort (Debug and Release alike) inside
    // extractFrameLightingData() itself -- not a Result at all in
    // production; reaching it terminates the process before control
    // could ever return here, so it is likewise never a partial
    // cameraData write, but for a different reason (the process is
    // already gone, not that an Err was gracefully handled). Both
    // reachable-in-principle failures are, for different reasons, never
    // a partial write -- neither is a Result-based transactional
    // rollback of an in-flight write. A degenerate light Transform
    // reaching case (1) is an unrecoverable construction-bug indicator,
    // matching extractCameraMatrices()'s own identical "should never
    // happen" treatment at this same call site's own sibling check
    // above.
    ATLANTIS_LOG_ERROR("runFrame(): extractFrameLightingData() failed");
    lifecycle_.markFailed();
    return;
  }
  // reinterpret_cast through the already-obtained cameraData pointer
  // (Buffer::mappedData() is mapped once, at construction -- a second
  // call would return the identical pointer) rather than a second,
  // independent mappedData() call, keeping this write visibly,
  // textually anchored to the camera-portion write immediately above.
  // A full struct assignment -- all 176 bytes, every frame -- so a light
  // count that has decreased since the previous frame leaves no stale
  // trailing slot bytes (extractFrameLightingData() itself already
  // value-initializes a fresh result every call).
  auto* lightingData = reinterpret_cast<FrameLightingData*>(cameraData + 32);
  FrameLightingData frameLighting = lightingResult.value();

  // Plan 0023 Milestone 2 (ADR-0062's own Accepted Amendment): tail-only
  // CameraWorldPositionData write, unconditional every frame like the
  // camera-matrix and lighting writes immediately above -- appended
  // after FrameLightingData's own 176 bytes (44 floats), landing at
  // absolute byte offset 304 (32 + 44 = 76 floats in). Derived from the
  // same cameraWorldMatrix already extracted above for
  // extractCameraMatrices(), independently, via extractCameraWorldPosition().
  auto* cameraWorldPositionData =
      reinterpret_cast<CameraWorldPositionData*>(cameraData + kCameraUniformWorldPositionOffsetBytes / sizeof(float));
  *cameraWorldPositionData = extractCameraWorldPosition(cameraWorldMatrix);
  // Plan 0042 Milestone 3 (Spec 0042 R7): the same position, for
  // drawFrame()'s back-to-front ordering of blended draws.
  [[maybe_unused]] const std::array<float, 3> cameraWorldPosition{cameraWorldPositionData->x, cameraWorldPositionData->y,
                                                                  cameraWorldPositionData->z};

  // Spec 0289 R2 / ADR 0326 D1-D2: apply live atmosphere overrides and merge dynamic Point/Spot lights
  // before shadow computation, ClusterLightData build, and temporalContent() digesting.
  FogData frameFog = extractFogData(cameraComponent.fog);
  lightHost_.applyAtmosphereOverride(frameLighting, frameFog);
  LocalLightSpotData spotData{};
  lightHost_.mergeIntoFrameLighting(frameLighting, spotData, cameraWorldPosition);
  ATL_PROFILE_VALUE("lights_directional", frameLighting.directionalLightCount);
  ATL_PROFILE_VALUE("lights_point", frameLighting.pointLightCount);

  // Plan 0025/P3: the final 144 bytes are SH9 float4 coefficients. During
  // first-frame realization they come from the still-owned CPU payload; on
  // later frames the persistent environment aggregate retains the small
  // uniform payload after the large CPU texture arrays have been released.
  float* irradianceSh = cameraData + kCameraUniformIrradianceShOffsetBytes / sizeof(float);
  const std::array<float, 36>* irradianceShSource = nullptr;
  if (lightHost_.skyAtmosphere().enabled && lightHost_.skyAtmosphere().driveAmbientSh) {
    irradianceShSource = &lightHost_.resolveProceduralSkyIrradianceSh(frameLighting);
  } else if (environmentData_.has_value()) {
    irradianceShSource = &environmentData_->irradianceSh;
  } else if (environmentLightingResources_.has_value()) {
    irradianceShSource = &environmentLightingResources_->irradianceSh;
  }
  writeEnvironmentIrradianceSh(std::span<float, 36>(irradianceSh, 36), irradianceShSource);

  // Plan 0027 Milestone 9 fix (ADR-0072 D-1/P5): the light-space view/
  // projection pair -- computed by scene_extraction.cpp's own
  // computeShadowLightSpaceMatrices() (P4/P11), the same production
  // implementation the shadow discriminator tests call, never a
  // separately maintained copy -- written unconditionally, every frame,
  // into BOTH the main camera buffer's own 464-byte tail offset (float
  // index 116) and shadowLightSpaceBuffer_'s own independent 128-byte
  // buffer, identical values in both. Identity (P11's own
  // no-directional-light sentinel -- a zero 4x4 "projection" would be
  // singular) when no directional light is configured this frame;
  // shadowCasterDrawItems (below, at the drawFrame() call site) is then
  // also empty, so neither value is ever actually read by
  // computeShadowFactor() (pbr_direct_lit.slang/pbr_ibl.slang) in that
  // case.
  const bool hasDirectionalLight = frameLighting.directionalLightCount > 0;
  Mat4 lightSpaceView = identityMatrix();
  Mat4 lightSpaceProjection = identityMatrix();
  if (hasDirectionalLight) {
    const auto& gpuDirection = frameLighting.directionalLights[0].direction;
    const CameraMatrices lightSpaceMatrices =
        computeShadowLightSpaceMatrices(Vec3{gpuDirection[0], gpuDirection[1], gpuDirection[2]}, shadowDepthOffset, shadowWidth);
    lightSpaceView = lightSpaceMatrices.view;
    lightSpaceProjection = lightSpaceMatrices.projection;
  }
  float* lightSpaceTail = cameraData + kCameraUniformLightSpaceOffsetBytes / sizeof(float);
  std::memcpy(lightSpaceTail, lightSpaceView.data(), sizeof(float) * 16);
  std::memcpy(lightSpaceTail + 16, lightSpaceProjection.data(), sizeof(float) * 16);
  auto* shadowLightSpaceData = static_cast<float*>(renderPipeline_->shadowLightSpaceBuffer().mappedData());
  std::memcpy(shadowLightSpaceData, lightSpaceView.data(), sizeof(float) * 16);
  std::memcpy(shadowLightSpaceData + 16, lightSpaceProjection.data(), sizeof(float) * 16);

  // Plan 0043 P5 (Spec 0043 R5): the FogData tail, from the active
  // camera (with optional Spec 0289 AtmosphereOverride applied), written
  // unconditionally every frame -- density 0 (off) when no fog is active.
  auto* fogData = reinterpret_cast<FogData*>(cameraData + kCameraUniformFogOffsetBytes / sizeof(float));
  *fogData = frameFog;

  // Plan 0061 Stage 2 (ADR-0122 D1-D2): the cluster masks, built on this thread from the merged lighting
  // and camera matrices written above, into the region after FogData.
  {
    ATL_PROFILE_SCOPE("ClusterBuild");
    // Built into a CPU-side local, then copied once: the mapped block is only ever written, never read back.
    const ClusterLightData clusterLightData =
        buildClusterLightData(frameLighting, extractionResult.value());
    std::memcpy(cameraData + kCameraUniformClusterOffsetBytes / sizeof(float), &clusterLightData, sizeof(clusterLightData));
  }

  // Plan 0015 Section D10: knownMeshAssetIds is meshResourceMap_'s own
  // key set, collected once per frame (not once per entity) -- passed
  // to resolveMeshAsset() for the membership check; meshResourceMap_
  // itself is then queried directly by AssetId for the actual Mesh,
  // exactly as scene_extraction.h's own updated resolveMeshAsset()
  // doc comment describes.
  std::vector<atlantis::asset_system::AssetId> knownMeshAssetIds;
  knownMeshAssetIds.reserve(meshResourceMap_.size());
  for (const auto& [assetId, mesh] : meshResourceMap_) knownMeshAssetIds.push_back(assetId);
  ATL_PROFILE_SCOPE_END(extractionZone1);

  // Plan 0018 Section P12 (Spec 0018 D8 step 1): the pending set is a
  // pure function of current state, recomputed every frame. referencedMaterialIds
  // is collected from the baked scene's node-ordered renderables
  // (collectRenderables()) -- never an unordered_map -- so
  // realizePendingMaterials()'s own upload-pass recording order stays
  // reproducible frame-to-frame (Human Review Approval item 3).
  // Spec 0051 (Plan 0051 P3): one collection per frame feeds both the
  // referenced-material list and the DrawItem walk below.
  ATL_PROFILE_SCOPE_NAMED(extractionZone2, "RenderExtraction");
  animationHost_.beginFrameStats();
  animationHost_.syncSocketAttachments(*scene_);
  const std::vector<RenderableExtractionInput> renderables = collectRenderables(*scene_);
  ATL_PROFILE_VALUE("renderables_total", renderables.size());
  const std::vector<atlantis::asset_system::AssetId> referencedMaterialIds =
      collectReferencedMaterialIds(renderables);
  std::vector<atlantis::asset_system::AssetId> alreadyRealizedMaterialIds;
  alreadyRealizedMaterialIds.reserve(materialResourceMap_.size());
  for (const auto& [assetId, material] : materialResourceMap_) alreadyRealizedMaterialIds.push_back(assetId);
  // Plan 0052 J2: only materials the scene load loaded can be realized; an
  // entity naming another (a client's SetProperty can) is skipped by the
  // DrawItem walk below as unresolvable, never fatal.
  const std::vector<atlantis::asset_system::AssetId> pendingMaterialIds = computePendingMaterialIds(
      loadedMaterialIdsOnly(referencedMaterialIds, materialDataMap_), alreadyRealizedMaterialIds);
  ATL_PROFILE_SCOPE_END(extractionZone2);

  const rhi::SampledTexture* lookLutTexture = resolveLookLutTexture(cameraComponent);
  if (lifecycle_.state() == RuntimeLifecycleState::Failed) return;
  ATL_PROFILE_SCOPE_NAMED(runtimeZone2, "Runtime");
  auto commandListResult = device_->createCommandList();
  if (commandListResult.isErr()) {
    ATLANTIS_LOG_ERROR("createCommandList() failed");
    lifecycle_.markFailed();
    return;
  }
  std::unique_ptr<atlantis::rhi::CommandList> commandList = std::move(commandListResult.value());
  ATL_PROFILE_NAME_COMMAND_LIST(*commandList, "frame");

  // Plan 0025/M7: realize the fixed environment once, on the first drawable
  // frame. Both uploads are recorded before all material uploads and the draw
  // graph in this same CommandList. Nothing is published yet.
  std::optional<EnvironmentLightingCandidate> environmentCandidate;
  if (environmentData_.has_value() && !environmentLightingResources_.has_value()) {
    auto environmentCandidateResult = realizeEnvironmentCandidate(*device_, *environmentData_);
    if (environmentCandidateResult.isErr()) {
      ATLANTIS_LOG_ERROR("realizeEnvironmentCandidate() failed");
      lifecycle_.markFailed();
      return;
    }
    environmentCandidate.emplace(std::move(environmentCandidateResult.value()));
    recordEnvironmentUploads(*commandList, *environmentCandidate);
  }

  const bool environmentEnabled = environmentData_.has_value() || environmentLightingResources_.has_value();

  // Plan 0018 Section P12 (Spec 0018 D8 steps 2-3): records any pending
  // materials' own upload passes into commandList BEFORE the draw graph
  // below -- exactly one CommandList, exactly one submit() covers both
  // (Pre-draft verification [Claim a]). Plan 0046 Milestone 1: skipped
  // when nothing is pending (it would record nothing).
  // Plan 0046 Milestone 1 (ADR-0096, Plan 0046 P3): the default emissive
  // texture is created on the first frame with materials to realize, its
  // upload recorded ahead of theirs in this same CommandList; its staging
  // buffer lives to this function's end, past the waitIdle() below.
  std::unique_ptr<atlantis::rhi::Buffer> defaultEmissiveStagingBuffer;
  std::unordered_map<atlantis::asset_system::AssetId, RealizedMaterialCandidate> realizedCandidates;
  if (!pendingMaterialIds.empty()) {
    if (!defaultEmissiveTexture_) {
      auto defaultEmissiveResult = createDefaultEmissiveTexture(*device_, *commandList);
      if (defaultEmissiveResult.isErr()) {
        ATLANTIS_LOG_ERROR("createDefaultEmissiveTexture() failed");
        lifecycle_.markFailed();
        return;
      }
      defaultEmissiveTexture_ = std::move(defaultEmissiveResult.value().texture);
      defaultEmissiveStagingBuffer = std::move(defaultEmissiveResult.value().stagingBuffer);
    }
    const auto& sh = renderPipeline_->shaders();
    const TerrainSplatShaderSet terrainShaders{
        .vertexInputLayout = &sh.pbrTerrainSplatIbl.layout,
        .vertexSpirv = &sh.pbrTerrainSplatIbl.vertexSpirv,
        .iblFragmentSpirv = &sh.pbrTerrainSplatIbl.fragmentSpirv,
        .directLitFragmentSpirv = &sh.pbrTerrainSplatDirectLit.fragmentSpirv,
        .arrayVertexInputLayout = sh.pbrTerrainSplatArrayIbl.populated() ? &sh.pbrTerrainSplatArrayIbl.layout : nullptr,
        .arrayVertexSpirv = sh.pbrTerrainSplatArrayIbl.populated() ? &sh.pbrTerrainSplatArrayIbl.vertexSpirv : nullptr,
        .arrayIblFragmentSpirv =
            sh.pbrTerrainSplatArrayIbl.populated() ? &sh.pbrTerrainSplatArrayIbl.fragmentSpirv : nullptr,
        .arrayDirectLitFragmentSpirv =
            sh.pbrTerrainSplatArrayDirectLit.populated() ? &sh.pbrTerrainSplatArrayDirectLit.fragmentSpirv : nullptr,
    };
    realizedCandidates =
        realizePendingMaterials(*device_, *commandList, sh.unlitTextured.layout, sh.unlitTextured.vertexSpirv,
                                sh.unlitTextured.fragmentSpirv, sh.litTextured.layout,
                                sh.litTextured.vertexSpirv, sh.litTextured.fragmentSpirv, sh.pbrDirectLit.layout,
                                sh.pbrDirectLit.vertexSpirv, sh.pbrDirectLit.fragmentSpirv, sh.pbrIbl.layout,
                                sh.pbrIbl.vertexSpirv, sh.pbrIbl.fragmentSpirv, sh.pbrDirectLitNormalMap.layout,
                                sh.pbrDirectLitNormalMap.vertexSpirv, sh.pbrDirectLitNormalMap.fragmentSpirv,
                                sh.pbrIblNormalMap.layout, sh.pbrIblNormalMap.vertexSpirv,
                                sh.pbrIblNormalMap.fragmentSpirv, sh.pbrClearcoatIbl.layout,
                                sh.pbrClearcoatIbl.vertexSpirv, sh.pbrClearcoatIbl.fragmentSpirv,
                                sh.pbrClearcoatIblNormalMap.layout, sh.pbrClearcoatIblNormalMap.vertexSpirv,
                                sh.pbrClearcoatIblNormalMap.fragmentSpirv, sh.pbrSheenIbl.layout,
                                sh.pbrSheenIbl.vertexSpirv, sh.pbrSheenIbl.fragmentSpirv,
                                sh.pbrSheenIblNormalMap.layout, sh.pbrSheenIblNormalMap.vertexSpirv,
                                sh.pbrSheenIblNormalMap.fragmentSpirv, sh.pbrAnisotropicIbl.layout,
                                sh.pbrAnisotropicIbl.vertexSpirv, sh.pbrAnisotropicIbl.fragmentSpirv,
                                sh.pbrAnisotropicIblNormalMap.layout, sh.pbrAnisotropicIblNormalMap.vertexSpirv,
                                sh.pbrAnisotropicIblNormalMap.fragmentSpirv, environmentEnabled, pendingMaterialIds,
                                sampledTextureResourceMap_, materialDataMap_, textureDataMap_,
                                *defaultEmissiveTexture_, sh.packedFragmentSpirv, sh.packedNormalFragmentSpirv,
                                sh.occlusionFragmentSpirv, sh.occlusionPackedFragmentSpirv,
                                sh.occlusionNormalFragmentSpirv, sh.occlusionNormalPackedFragmentSpirv
#ifdef ATLANTIS_OPAQUE_PROBE
                                , probeDeferred_ ? &probeWriterShaders_ : nullptr
#endif
                                , (sh.pbrTerrainSplatIbl.populated() || sh.pbrTerrainSplatArrayIbl.populated())
                                      ? &terrainShaders
                                      : nullptr
                                );
#ifdef ATLANTIS_OPAQUE_PROBE
    if (realizedCandidates.size() != pendingMaterialIds.size()) {
      ATLANTIS_LOG_ERROR("Opaque probe refused: incomplete material realization");
      lifecycle_.markFailed();
      return;
    }
#endif
  }
  // Plan 0018 Section P12 (Spec 0018 D8 step 5): gated on "at least one
  // material was newly realized this frame" -- NOT narrowed to "at least
  // one NEW TEXTURE was uploaded this frame". A realized candidate whose
  // own texture already exists (D10 dedup against a texture a DIFFERENT
  // material realized in an earlier frame) still creates a brand-new
  // Sampler/Pipeline this frame, bound into this frame's own
  // just-submitted CommandList; if it is not moved into the persistent
  // resource maps below, it is destroyed via ordinary RAII when
  // realizedCandidates goes out of scope at the end of this function --
  // unsafe without this frame's own waitIdle() (submit()'s own internal
  // drain only ever confirms the PREVIOUS frame's work, never this one),
  // and it would also mean this material is never actually cached
  // (computePendingMaterialIds() would find it "pending" again every
  // subsequent frame, forever).
  const bool anyMaterialRealizedThisFrame = !realizedCandidates.empty();

  // Plan 0024 Milestone 6 (correction, ADR-0068 D-4): formatRebuildFailedThisFrame
  // can no longer be true by the time execution reaches this point --
  // it only ever gates effectiveOutputTransformPipeline (above), and a
  // true value there resolves that pointer to nullptr, which the guard
  // above this point has already returned on. The former unconditional
  // "rebuild failure means nothing is safe to draw" override (Plan 0018
  // Section P13/Human Review Approval item 4) is retired along with it:
  // materials are no longer format-dependent, so a format-change event
  // (successful or not) has no bearing on which materials are safe to
  // resolve any more.
  std::vector<atlantis::asset_system::AssetId> knownMaterialIds = alreadyRealizedMaterialIds;
  for (const auto& [assetId, candidate] : realizedCandidates) knownMaterialIds.push_back(assetId);

  ATL_PROFILE_VALUE("materials_realized", realizedCandidates.size());
  ATL_PROFILE_SCOPE_END(runtimeZone2);
  ATL_PROFILE_SCOPE_NAMED(extractionZone3, "RenderExtraction");
  atlantis::rhi::Buffer* skinJointPaletteBuffer = animationHost_.prepareGpuPalette(*device_);
  std::vector<DrawItem> drawItems;
  // Realize resources from the full scene above so ordinary captures remain complete.
  const bool filterViewport = !gameView && filteredViewportDraw();
  const bool filterInactive = !inactiveEntities_.empty();
  const auto visible = (filterViewport || filterInactive)
      ? std::optional{collectVisibleRenderables(*scene_, [this, filterViewport, filterInactive](auto entity) {
          return (!filterViewport || viewportVisible(entity)) && (!filterInactive || !isEntityInactive(entity));
        })}
      : std::nullopt;
  const auto appendDrawItems = [&]<bool selectReceiver>() {
    for (const RenderableExtractionInput& renderable : visible ? *visible : renderables) {
      const auto resolveResult = resolveMeshAsset(renderable.renderable.meshAsset, knownMeshAssetIds);
      if (resolveResult.isErr()) {
        // Recoverable, per-entity: a single bad reference should not
        // halt an otherwise-valid scene, matching the general "keep
        // going, log, retry/skip" philosophy the existing extent-change
        // retry logic above already establishes.
        ATLANTIS_LOG_ERROR("runFrame(): resolveMeshAsset() could not resolve a Renderable entity's own AssetId");
        continue;
      }

      // Plan 0018 Section P14 (Spec 0018 D4's three-state semantics):
      // absent -> fallbackMaterial_ (always valid once Running, Plan 0024
      // Milestone 6 correction); present -> a real, asset-sourced
      // Material, resolved through a priority chain (this frame's own
      // newly-realized candidates first, then the existing, already-
      // realized materialResourceMap_); present but resolved by neither
      // -> skip this entity for this frame only (never the fallback --
      // D4 case 3, distinct from case 1 by construction).
      const atlantis::renderer::Material* resolvedMaterial = fallbackMaterial_.get();
      if (const auto& materialAsset = renderable.renderable.materialAsset; materialAsset.has_value()) {
        const auto materialResolveResult = resolveMaterialAsset(*materialAsset, knownMaterialIds);
        if (materialResolveResult.isErr()) {
          ATLANTIS_LOG_ERROR(
              "runFrame(): resolveMaterialAsset() could not resolve a Renderable entity's own material AssetId -- "
              "skipping this entity for this frame only");
          continue;
        }

        // Plan 0019 Section P15: gated on this entity's OWN
        // MaterialAssetData.kind (already loaded by Phase 1, into
        // materialDataMap_, read here a second time -- never a new
        // load) -- an UnlitTextured-bound entity, or one with no
        // material at all (the untextured fallback path, handled
        // outside this if block entirely), is never checked.
        // ADR-0134 D2 (Spec 0067, superseding Spec 0019 D7): the lit
        // shaders transform normals by the world 3x3's cofactor, correct
        // for any invertible matrix, so only a degenerate one is skipped
        // -- by the one predicate the capture path and pickRenderable()
        // also call.
        const auto materialDataIt = materialDataMap_.find(*materialAsset);
        ATLANTIS_CHECK_MSG(materialDataIt != materialDataMap_.end(),
                            "runFrame(): a resolveMaterialAsset()-confirmed material AssetId must already be a key "
                            "in materialDataMap_ (Phase 1 load)");
        if (materialDataIt->second.kind == atlantis::asset_system::MaterialKind::LitTextured ||
            materialDataIt->second.kind == atlantis::asset_system::MaterialKind::PbrDirectLit) {
          const auto normalTransformResult = checkInvertibleNormalTransform(renderable.worldMatrix);
          if (normalTransformResult.isErr()) {
            // Recoverable, per-entity, per-frame -- never scene-load-
            // fatal, matching this loop's own established "keep going,
            // log, skip" philosophy for a bad mesh/material reference.
            ATLANTIS_LOG_ERROR(
                "runFrame(): a LitTextured- or PbrDirectLit-bound entity's own world matrix is degenerate "
                "(checkInvertibleNormalTransform()) -- skipping this entity for this frame only");
            continue;
          }
        }

        resolvedMaterial = nullptr;
        if (const auto it = realizedCandidates.find(*materialAsset); it != realizedCandidates.end()) {
          resolvedMaterial = it->second.material.get();
        }
        if (!resolvedMaterial) {
          const auto it = materialResourceMap_.find(*materialAsset);
          if (it != materialResourceMap_.end()) resolvedMaterial = it->second.get();
        }
        ATLANTIS_CHECK_MSG(resolvedMaterial != nullptr,
                            "runFrame(): resolveMaterialAsset() succeeded but no source map actually had the id -- "
                            "knownMaterialIds must be out of sync with its own sources");
      }

      DrawItem item;
      item.mesh = &resolveMeshForEntity(renderable.entity, renderable.renderable.meshAsset);
      item.material = resolvedMaterial;
      item.objectToWorld = renderable.worldMatrix;
      if (skinJointPaletteBuffer != nullptr) {
        const EntitySkinBinding skinBinding = animationHost_.skinBindingForEntity(renderable.entity);
        item.skinBuffer = skinBinding.skinBuffer;
        item.skinJointPaletteOffset = skinBinding.jointPaletteOffset;
        item.prevSkinJointPaletteOffset = skinBinding.prevJointPaletteOffset;
      }
      if (lodHost_.hasGroups()) {
        lodHost_.attachToDrawItem(renderable.entity, renderable.renderable.meshAsset, item, /*trackHysteresis=*/true);
      }
      if (windHost_.hasProfiles()) {
        windHost_.attachToDrawItem(renderable.renderable.meshAsset, item, &lodHost_);
      }
      if (resolvedMaterial->alphaMode() != renderer::MaterialAlphaMode::Blend &&
          resolvedMaterial->alphaMode() != renderer::MaterialAlphaMode::Additive) {
        item.dynamicBodyId =
            (static_cast<std::uint64_t>(renderable.entity.generation() & 0xFFFFFFFFULL) << 32U) |
            (static_cast<std::uint64_t>(renderable.entity.index()) + 1ULL);
      }
      if (!entityEmissiveOverrides_.empty()) {
        if (const auto oit = entityEmissiveOverrides_.find(renderable.entity); oit != entityEmissiveOverrides_.end()) {
          item.emissiveOverride = oit->second;
          item.hasEmissiveOverride = true;
        }
      }
      if (!item.hasEmissiveOverride && renderable.renderable.emissiveOverride) {
        item.emissiveOverride = renderable.renderable.emissiveColor;
        item.hasEmissiveOverride = true;
      }
      if constexpr (selectReceiver) item.planarReceiver = isPlanarReceiver(renderable);
      drawItems.push_back(item);
    }
  };
  if (planarReceiver_) {
    appendDrawItems.template operator()<true>();
  } else {
    appendDrawItems.template operator()<false>();
  }
  lastDrawItemCount_ = drawItems.size();

  std::optional<renderer::PlanarSurface> planarSurface;
  if (planarReceiver_) planarSurface = toRendererPlanarSurface(planarReceiver_->surface);
  const std::optional<renderer::WaterPlanarRequest> waterPlanarRequest =
      planarSurface ? std::nullopt : waterHost_.primaryPlanarRequest();
  const auto prepareCameraState =
      toRendererCameraState(extractionResult.value(), cameraWorldMatrix, *cameraWorldPositionData);
  const std::optional<renderer::LodCameraParams> precomputedLodCamera =
      lodHost_.hasGroups()
          ? std::optional(lodHost_.makeCameraParams(prepareCameraState.worldPosition, prepareCameraState.projection))
          : std::nullopt;
  auto prepareEffects = toRendererEffects(cameraComponent, lookLutTexture, blackSkyBackground_, diffuseGiMode_,
                                          specularGiMode_,
                                          renderer::ViewContactShadowSettings{
                                              lightHost_.contactShadows().strength,
                                              lightHost_.contactShadows().lengthMeters,
                                              lightHost_.contactShadows().thicknessMeters,
                                              lightHost_.contactShadows().distanceScale,
                                          },
                                          giQualityTier_.value_or(GiQualityTier::High));
  prepareEffects.waterWetness = waterHost_.primaryWetnessState();
  const ColorGradingSettings& cg = lightHost_.colorGrading();
  prepareEffects.colorGrading = renderer::ViewColorGradingSettings{
      .toneMapOperator = static_cast<renderer::ToneMapOperator>(cg.toneMapOperator),
      .exposureBiasEv = cg.exposureBiasEv,
      .contrast = cg.contrast,
      .saturation = cg.saturation,
      .temperature = cg.temperature,
      .tint = cg.tint,
      .agxPunchy = cg.agxPunchy,
      .liftRgb = cg.liftRgb,
      .gammaRgb = cg.gammaRgb,
      .gainRgb = cg.gainRgb,
  };
  prepareEffects.giDebugView = giDebugView_;
  prepareEffects.volumetricFog = toRendererVolumetricFog(lightHost_.volumetricFog());
  std::uint64_t cameraIdentity = 0;
  if (activeCameraEntity_) {
    cameraIdentity = 14695981039346656037ULL;
    cameraIdentity = (cameraIdentity ^ activeCameraEntity_->index()) * 1099511628211ULL;
    cameraIdentity = (cameraIdentity ^ activeCameraEntity_->generation()) * 1099511628211ULL;
    if (cameraIdentity == 0) cameraIdentity = 1;
  }
  lightHost_.mergeAreaLights(lightInputs, mergedAreaLightsScratch_);
  syncDynamicDiffuseGi(visible ? *visible : renderables, /*waitForCompletion=*/false);
  maybeScrollDiffuseGiVolume(cameraWorldMatrix, /*waitForCompletion=*/false);
  populateAreaLightGpuScratch();
  const bool frameHasEnvironment = environmentCandidate.has_value() || environmentLightingResources_.has_value();
  const auto diffuseGiLightingChange =
      trackDiffuseGiLightingChange(frameLighting, spotData, frameHasEnvironment && !blackSkyBackground_);
  renderer::LiveViewPrepareInput prepareInput{
      .extent = currentExtent,
      .targetFormat = currentFormat,
      .renderPathRequest = renderPathRequest_,
      .camera = prepareCameraState,
      .effects = prepareEffects,
      .hasEnvironment = frameHasEnvironment,
      .environmentUploadingThisFrame = environmentCandidate.has_value(),
      .hasDirectionalLight = hasDirectionalLight,
      .localShadowLight = toRendererLocalShadowLight(frameLighting),
      .planarSurface = planarSurface ? &*planarSurface : nullptr,
      .waterPlanar = waterPlanarRequest ? &*waterPlanarRequest : nullptr,
      .lodCamera = precomputedLodCamera ? &*precomputedLodCamera : nullptr,
      .drawItems = drawItems,
      .materialsAddedThisFrame = !realizedCandidates.empty(),
      .sceneGeneration = sceneGeneration_,
      .cameraIdentity = cameraIdentity,
      .temporalSource = temporalSource,
      .enableDeferredPath = kEnableDeferredPath,
#ifdef ATLANTIS_OPAQUE_PROBE
      .allowPlanar = false,
      .preserveSampleableDepth = probeDeferred_ || decalHost_.hasDecals() || waterHost_.hasWaterSurfaces() || vfxHost_.needsSampleableDepth(),
#else
      .allowPlanar = true,
      .preserveSampleableDepth = decalHost_.hasDecals() || waterHost_.hasWaterSurfaces() || vfxHost_.needsSampleableDepth(),
#endif
      .diffuseGiSurfaceCache = (diffuseGiSurfaceCache_ && !diffuseGiSurfaceCache_->bomWords.empty())
                                   ? &*diffuseGiSurfaceCache_
                                   : nullptr,
      .diffuseGiLightingChange = diffuseGiLightingChange,
      .diffuseGiAreaLights = areaLightGpuScratch_,
      .diffuseGiFarFieldLighting = makeFarFieldLighting(frameLighting, irradianceShSource),
      .hasVfxParticles = vfxHost_.hasVisibleParticles(),
  };
  const SurfaceRealismSettings& surfaceRealism = lightHost_.surfaceRealism();
  SkyAtmosphereData skyAtmosphereData = toGpuSkyAtmosphereData(lightHost_.skyAtmosphere());
  skyAtmosphereData.cloudParams1[3] = surfaceRealism.foliageTranslucency;
  if (cameraComponent.temporalAntialiasing) {
    prepareInput.temporalContentDigest =
        temporalContent(drawItems, frameLighting, spotData, shadowDepthOffset, shadowWidth, shadowCascadeDistance,
                        frameFog, &areaLightGpuScratch_, &prepareEffects.volumetricFog, &skyAtmosphereData,
                        &surfaceRealism);
    if (frameLighting.localShadowPointSlot != 0) {
      FrameLightingData fallbackLighting = frameLighting;
      fallbackLighting.localShadowPointSlot = 0;
      prepareInput.temporalContentDigestFallback =
          temporalContent(drawItems, fallbackLighting, spotData, shadowDepthOffset, shadowWidth, shadowCascadeDistance,
                          frameFog, &areaLightGpuScratch_, &prepareEffects.volumetricFog, &skyAtmosphereData,
                          &surfaceRealism);
    } else {
      prepareInput.temporalContentDigestFallback = prepareInput.temporalContentDigest;
    }
  }

  const renderer::PreparedLiveView prepared = renderPipeline_->prepareLiveView(liveView_, prepareInput);
  lastGiStats_ = prepared.giStats;
  if (prepared.fatalMaterialRestoreFailure) {
    lifecycle_.markFailed();
    return;
  }
  if (!prepared.localShadowActive) frameLighting.localShadowPointSlot = 0;

  std::optional<renderer::DirectionalShadowCascadeInput> directionalCascades;
  DirectionalShadowCascadeData cascadeData{};
  if (hasDirectionalLight && shadowCascadeDistance > 0.0f && !liveView_.directionalCascadeUnavailable) {
    if (!liveView_.directionalCascadeAtlas) {
      auto [atlas, tileSize] = renderPipeline_->createDirectionalCascadeAtlas("directional-cascade-atlas");
      liveView_.directionalCascadeAtlas = std::move(atlas);
      liveView_.directionalCascadeTileSize = tileSize;
    }
    if (liveView_.directionalCascadeAtlas && liveView_.directionalCascadeTileSize > 0 &&
        renderPipeline_->prepareDirectionalCascadePipelines(liveView_.maskShadowCasters, drawItems,
                                                            liveView_.maskShadowPipelinesByDrawItem)) {
      const auto& gpuDirection = frameLighting.directionalLights[0].direction;
      const CameraMatrices unjitteredCam{prepared.unjitteredCamera.view, prepared.unjitteredCamera.projection};
      cascadeData = computeDirectionalShadowCascades(
          unjitteredCam, Vec3{gpuDirection[0], gpuDirection[1], gpuDirection[2]}, shadowCascadeDistance,
          liveView_.directionalCascadeTileSize);
      if (surfaceRealism.shadowSoftnessTan > 0.0f) {
        cascadeData.params[2] = surfaceRealism.shadowSoftnessTan;
        cascadeData.params[3] = surfaceRealism.shadowMaxPenumbraTexels;
      }
      frameLighting.directionalShadowCascadeCount = kDirectionalShadowCascadeCount;
      directionalCascades.emplace(renderer::DirectionalShadowCascadeInput{
          .atlas = *liveView_.directionalCascadeAtlas,
          .opaquePipeline = *renderPipeline_->localShadowCaster(),
          .cascadeViewProjections = {cascadeData.viewProjection[0], cascadeData.viewProjection[1],
                                     cascadeData.viewProjection[2], cascadeData.viewProjection[3]},
          .tileSize = liveView_.directionalCascadeTileSize,
          .maskPipelinesByDrawItem = liveView_.maskShadowPipelinesByDrawItem,
      });
    } else {
      liveView_.directionalCascadeUnavailable = true;
      frameLighting.directionalShadowCascadeCount = 0;
    }
  } else {
    frameLighting.directionalShadowCascadeCount = 0;
  }
  const VegetationWindData windData = windHost_.toUniformData();
  std::memcpy(cameraData + kCameraUniformShadowCascadeOffsetBytes / sizeof(float), &cascadeData, sizeof(cascadeData));
  std::memcpy(cameraData + kCameraUniformSpotOffsetBytes / sizeof(float), &spotData, sizeof(spotData));
  std::memcpy(cameraData + kCameraUniformWindOffsetBytes / sizeof(float), &windData, sizeof(windData));
  std::memcpy(cameraData + kCameraUniformSkyAtmosphereOffsetBytes / sizeof(float), &skyAtmosphereData,
              sizeof(skyAtmosphereData));
  *lightingData = frameLighting;
  ATL_PROFILE_VALUE("uniform_write_bytes", kCameraUniformBufferSizeBytes + 128);  // camera buffer + light-space buffer
  std::memcpy(cameraData + 16, prepared.beautyCamera.projection.data(), sizeof(Mat4));
  if (prepared.shadowGradeFailed) return;

  std::optional<renderer::PlanarReflectionInput> planar;
  if (prepared.planarView) {
    planar.emplace(writePlanarReflection(liveView_.planarResources, *prepared.planarView, *cameraBuffer_));
  }
  ATL_PROFILE_SCOPE_END(extractionZone3);

  std::optional<atlantis::renderer::EnvironmentLighting> environmentLightingView;
  if (environmentCandidate.has_value()) {
    environmentLightingView.emplace(environmentCandidate->resources.borrowedView());
  } else if (environmentLightingResources_.has_value()) {
    environmentLightingView.emplace(environmentLightingResources_->borrowedView());
  }

  const atlantis::rhi::ResourceState sceneFinalState =
      overlay_ ? atlantis::rhi::ResourceState::ShaderRead
               : (headlessOffscreen_ ? atlantis::rhi::ResourceState::TransferSource
                                     : atlantis::rhi::ResourceState::PresentSource);
  const std::optional<atlantis::renderer::ViewportOverlayDrawList> viewportOverlayList =
      !gameView && viewportOverlay_.has_value()
          ? viewportOverlayDrawList(*viewportOverlay_, currentFormat, filteredViewportDraw())
          : std::nullopt;
  const bool drawUi = !overlay_ && uiRenderHost_.hasBatches() && uiRenderHost_.prepareForFormat(*device_, currentFormat);
  const bool drawHud = !overlay_ && hudHost_.hasCommands() && hudHost_.prepareForFormat(*device_, currentFormat);
  std::optional<renderer::ProjectedDecalsInput> preparedDecals;
  std::optional<renderer::WaterSurfacesInput> preparedWater;
  const bool sampleableLiveDepth = liveView_.depthTexture && liveView_.depthTexture->isSampleable();
  if (sampleableLiveDepth && (decalHost_.hasDecals() || waterHost_.hasWaterSurfaces())) {
    const bool hasTransparentDraw = vfxHost_.hasVisibleParticles() || std::ranges::any_of(drawItems, [](const DrawItem& item) {
      return renderer::isTransparentAlphaMode(item.material->alphaMode());
    });
    const bool needLateBlend = !prepared.deferredActive && hasTransparentDraw &&
                               !(prepared.temporal && prepared.temporal->composition) &&
                               !(prepared.depthOfField && prepared.depthOfField->continuation);
    if (waterHost_.hasWaterSurfaces()) {
      const std::array<float, 4> planarScreenToUv =
          (prepared.planarView && waterPlanarRequest) ? prepared.planarView->screenToUv : std::array<float, 4>{};
      if (auto w = waterHost_.prepareForFrame(*device_, currentExtent, prepared.beautyCamera.view,
                                              prepared.beautyCamera.projection, prepared.primaryFrustumClip,
                                              needLateBlend, liveView_.hdrColorTarget.get(), planarScreenToUv,
                                              surfaceRealism.waterRainIntensity)) {
        preparedWater.emplace(*w);
      }
    }
    if (decalHost_.hasDecals()) {
      const bool decalBlendCont = needLateBlend && !preparedWater.has_value();
      if (auto d = decalHost_.prepareForFrame(*device_, currentExtent, prepared.beautyCamera.view,
                                              prepared.beautyCamera.projection, prepared.primaryFrustumClip,
                                              decalBlendCont, liveView_.hdrColorTarget.get())) {
        preparedDecals.emplace(*d);
      }
    }
  }
  syncAttachedVfxInstances();
  std::optional<renderer::VfxRenderInput> preparedVfx;
  if (vfxHost_.hasVisibleParticles()) {
    if (auto v = vfxHost_.prepareForFrame(*device_, prepared.unjitteredCamera.worldPosition,
                                          prepared.primaryFrustumClip, currentExtent, sampleableLiveDepth,
                                          liveView_.hdrColorTarget.get(), prepared.deferredHasProbeWorldGi)) {
      preparedVfx.emplace(*v);
    }
  }
#ifdef ATLANTIS_OPAQUE_PROBE
  std::optional<renderer::DeferredFrameInput> opaqueProbe;
  if (probeDeferred_) {
    const unsigned resolveKey = (environmentLightingView ? 1U : 0U) | (prepared.localShadowActive ? 2U : 0U);
    if (!prepareOpaqueProbe(currentExtent, drawItems, resolveKey)) {
      lifecycle_.markFailed();
      return;
    }
    std::array<rhi::HdrColorTarget*, 3> records{};
    std::ranges::transform(probeRecords_, records.begin(), [](const auto& ptr) { return ptr.get(); });
    const renderer::DeferredFrameConstants constants{
        renderer::inverseRelativeProjection(prepared.beautyCamera.view, prepared.beautyCamera.projection),
        {1.0f / currentExtent.width, 1.0f / currentExtent.height},
        0u,
        0u,
        {lightHost_.contactShadows().strength, lightHost_.contactShadows().lengthMeters,
         lightHost_.contactShadows().thicknessMeters, lightHost_.contactShadows().distanceScale}};
    opaqueProbe.emplace(renderer::DeferredFrameInput{records, *probeResolvers_[resolveKey], *probeSampler_, constants});
  } else if (!prepareOpaqueProbe(currentExtent, drawItems, 0)) {
    lifecycle_.markFailed();
    return;
  }
#endif
  const std::optional<renderer::DeferredTerrainBaseBlendInput> preparedTerrainBlend =
      (prepared.deferredActive && terrainBlendHost_.hasBaseBlend()) ? terrainBlendHost_.prepareForFrame(*device_)
                                                                    : std::nullopt;
  const std::optional<renderer::DeferredFoliageScatterInput> preparedFoliage =
      foliageFieldHost_.hasFoliageField()
          ? foliageFieldHost_.prepareForFrame(*device_, prepared.unjitteredCamera.view,
                                              prepared.unjitteredCamera.projection,
                                              prepared.unjitteredCamera.worldPosition)
          : std::nullopt;
  const std::optional<renderer::DeferredPbrDecalsInput> preparedPbrDecals =
      (prepared.deferredActive && sampleableLiveDepth && decalHost_.hasPbrDecals())
          ? decalHost_.prepareDeferredPbrForFrame(*device_, currentExtent, prepared.beautyCamera.view,
                                                  prepared.beautyCamera.projection, prepared.primaryFrustumClip,
                                                  liveView_.hdrColorTarget.get())
          : std::nullopt;
  commandList->beginFrameTiming();
  const atlantis::renderer::FrameEndStates sceneEnd = renderPipeline_->recordLiveView(
      liveView_, prepared, *commandList, overlay_ ? overlayViewportTarget() : *target,
      renderer::LiveViewRecordBindings{
          .cameraUniformBuffer = *cameraBuffer_,
          .outputTransformPipeline = *effectiveOutputTransformPipeline,
          .drawItems = drawItems,
          .shadowCasterDrawItems =
              hasDirectionalLight ? std::span<const DrawItem>(drawItems) : std::span<const DrawItem>(),
          .environmentLighting = environmentLightingView.has_value() ? &*environmentLightingView : nullptr,
          .planar = planar ? &*planar : nullptr,
#ifdef ATLANTIS_OPAQUE_PROBE
          .deferredOverride = opaqueProbe ? &*opaqueProbe : nullptr,
#endif
          .finalColorState =
              (viewportOverlayList || drawUi || drawHud) ? atlantis::rhi::ResourceState::ColorAttachmentOutput : sceneFinalState,
          .exposureCompensationEv = cameraComponent.exposureCompensationEv,
          .blackSkyBackground = blackSkyBackground_,
#ifdef ATLANTIS_OPAQUE_PROBE
          .opaqueOnly = true,
#endif
          .shadowFrustumClip =
              hasDirectionalLight ? std::optional(renderer::cameraViewProjection(lightSpaceView, lightSpaceProjection))
                                  : std::nullopt,
          .directionalCascades = directionalCascades ? &*directionalCascades : nullptr,
          .skinJointPaletteBuffer = skinJointPaletteBuffer,
          .projectedDecals = preparedDecals ? &*preparedDecals : nullptr,
          .waterSurfaces = preparedWater ? &*preparedWater : nullptr,
          .lodCamera = lodHost_.hasGroups()
                           ? std::optional(lodHost_.makeCameraParams(prepared.unjitteredCamera.worldPosition,
                                                                     prepared.unjitteredCamera.projection))
                           : std::nullopt,
          .vfxParticles = preparedVfx ? &*preparedVfx : nullptr,
          .wind = windHost_.isWindActive() ? std::optional(windHost_.toFrameWindParams()) : std::nullopt,
          .terrainBaseBlend = preparedTerrainBlend ? &*preparedTerrainBlend : nullptr,
          .foliageScatter = preparedFoliage ? &*preparedFoliage : nullptr,
          .deferredPbrDecals = preparedPbrDecals ? &*preparedPbrDecals : nullptr,
          .useProceduralSky = lightHost_.hasSkyAtmosphere(),
      });
  lodHost_.recordFrameStats(sceneEnd.stats);
  ATL_PROFILE_VALUE("renderables_drawn", sceneEnd.stats.primaryDrawn);
  ATL_PROFILE_VALUE("renderables_culled", sceneEnd.stats.primaryCulled);
  if (viewportOverlayList) {
    static_cast<void>(drawViewportOverlayInto(*commandList, overlay_ ? overlayViewportTarget() : *target, sceneEnd,
                                              (drawUi || drawHud) ? atlantis::rhi::ResourceState::ColorAttachmentOutput : sceneFinalState,
                                              extractionResult.value(), *viewportOverlayList));
  }
  if (drawUi) {
    uiRenderHost_.drawInto(renderPipeline_->renderer(), *device_, *commandList, *target,
                           atlantis::rhi::ResourceState::ColorAttachmentOutput,
                           drawHud ? atlantis::rhi::ResourceState::ColorAttachmentOutput : sceneFinalState);
  }
  if (drawHud) {
    hudHost_.drawInto(renderPipeline_->renderer(), *device_, *commandList, *target,
                      atlantis::rhi::ResourceState::ColorAttachmentOutput, sceneFinalState);
  }
  if (overlay_) drawOverlayInto(*commandList, *target);
  commandList->endFrameTiming();

  ATL_PROFILE_SCOPE_NAMED(submitZone, "Submit");
  auto submitResult = device_->submit(std::move(commandList), *target);
  const auto submitEndTime = std::chrono::steady_clock::now();
  ATL_PROFILE_SCOPE_END(submitZone);
  if (submitResult.isErr()) {
    renderPipeline_->commitLiveView(liveView_, prepared, false);
    ATLANTIS_LOG_ERROR("submit() failed");
    static_cast<void>(classifySubmitError(submitResult.error()));
    lifecycle_.markFailed();
    return;
  }

  renderPipeline_->commitLiveView(liveView_, prepared, true);
  ATL_PROFILE_SCOPE_NAMED(runtimeZone3, "Runtime");
  if (pendingOutputTransformPipeline.has_value()) {
    renderPipeline_->commitOutputTransformPipeline(currentFormat, std::move(*pendingOutputTransformPipeline));
    lastSeenFormat_ = currentFormat;
  }

  // Plan 0018 Section P12 (Spec 0018 D8 step 5): this extra CPU stall is
  // paid on any frame that newly realized at least one material -- not
  // narrowed to "newly uploaded a texture" (see anyMaterialRealizedThisFrame's
  // own comment above) -- never on an ordinary frame, and never merely
  // because a format rebuild also happened this frame (that hazard is
  // already fully closed by submit()'s own internal drain above, needing
  // no further wait). Blocks until this frame's own upload+draw work has
  // finished, at which point every staging Buffer this frame's own
  // realizedCandidates created is safe to destroy (via ordinary RAII,
  // when realizedCandidates itself goes out of scope at the end of this
  // function) and the SubmissionSignal present() receives below already
  // wraps an already-signaled VkSemaphore (Pre-draft verification
  // [Claim d]).
  if (anyMaterialRealizedThisFrame || environmentCandidate.has_value() || defaultEmissiveStagingBuffer) {
    ATL_PROFILE_SCOPE_NAMED(waitIdleZone, "WaitIdle");
    auto waitResult = device_->waitIdle();
    ATL_PROFILE_SCOPE_END(waitIdleZone);
    if (waitResult.isErr()) {
      ATLANTIS_LOG_ERROR("waitIdle() failed after a realization frame's own submit() -- treated as fatal, matching "
                          "shutdown()'s own identical severity for an unrecoverable wait");
      lifecycle_.markFailed();
      return;
    }
    // Only after waitIdle() succeeds does a newly-realized material
    // become visible to any FUTURE frame's own DrawItem resolution --
    // this frame's own drawItems above already used the local
    // candidates directly (D8 step 3's "visible the very frame it
    // succeeds" guarantee), so this publish is for frame N+1 onward.
    for (auto& [assetId, candidate] : realizedCandidates) {
      if (candidate.newSampledTexture) {
        sampledTextureResourceMap_.emplace(candidate.textureAssetId, std::move(candidate.newSampledTexture));
      }
      // Plan 0029 Section P15: the normal-map texture publishes into
      // the SAME sampledTextureResourceMap_ the base-color texture
      // already uses -- omitting this (unlike newSampledTexture above)
      // would destroy the just-uploaded normal-map SampledTexture when
      // realizedCandidates goes out of scope at the end of this
      // function, leaving the just-published Material's own
      // normalMapTexture() a dangling pointer on the very next frame.
      if (candidate.newNormalMapTexture) {
        sampledTextureResourceMap_.emplace(candidate.normalMapTextureAssetId,
                                            std::move(candidate.newNormalMapTexture));
      }
      // Plan 0046 Milestone 1: the emissive texture publishes the same way,
      // for the same dangling-pointer reason.
      if (candidate.newEmissiveTexture) {
        sampledTextureResourceMap_.emplace(candidate.emissiveTextureAssetId,
                                            std::move(candidate.newEmissiveTexture));
      }
      if (candidate.newPackedTexture) {
        sampledTextureResourceMap_.emplace(candidate.packedTextureAssetId, std::move(candidate.newPackedTexture));
      }
      if (candidate.newOcclusionTexture) {
        sampledTextureResourceMap_.emplace(candidate.occlusionTextureAssetId, std::move(candidate.newOcclusionTexture));
      }
      if (candidate.newMacroTintTexture) {
        sampledTextureResourceMap_.emplace(candidate.macroTintTextureAssetId, std::move(candidate.newMacroTintTexture));
      }
      if (candidate.newLayerAlbedoHeightTexture) {
        sampledTextureResourceMap_.emplace(candidate.layerAlbedoHeightTextureAssetId,
                                           std::move(candidate.newLayerAlbedoHeightTexture));
      }
      if (candidate.newLayerNormalTexture) {
        sampledTextureResourceMap_.emplace(candidate.layerNormalTextureAssetId,
                                           std::move(candidate.newLayerNormalTexture));
      }
      if (candidate.newLayerArmTexture) {
        sampledTextureResourceMap_.emplace(candidate.layerArmTextureAssetId, std::move(candidate.newLayerArmTexture));
      }
      if (candidate.newSplatWeight1Texture) {
        sampledTextureResourceMap_.emplace(candidate.splatWeight1TextureAssetId,
                                           std::move(candidate.newSplatWeight1Texture));
      }
      samplerResourceMap_.emplace(assetId, std::move(candidate.sampler));
      materialResourceMap_.emplace(assetId, std::move(candidate.material));
    }
    if (environmentCandidate.has_value()) {
      environmentLightingResources_.emplace(std::move(environmentCandidate->resources));
      ++environmentRevision_;
      environmentData_.reset();
    }
  }

  ATL_PROFILE_SCOPE_END(runtimeZone3);
  ATL_PROFILE_SCOPE_NAMED(presentZone, "Present");
  const auto presentStartTime = std::chrono::steady_clock::now();
  atlantis::rhi::PresentOutcome presentOutcome = atlantis::rhi::PresentOutcome::Accepted;
  if (headlessOffscreen_) {
    // Headless mode skips swapchain present; Device::submit()'s single-frame fence protects reuse (ADR 0361 D4).
    target.reset();
    submitResult.value().reset();
  } else {
    auto presentResult = presentation_->present(std::move(target), std::move(submitResult.value()));
    if (presentResult.isErr()) {
      ATLANTIS_LOG_ERROR("present() failed");
      static_cast<void>(classifyPresentationError(presentResult.error()));
      lifecycle_.markFailed();
      return;
    }
    presentOutcome = presentResult.value();
  }
  const auto presentEndTime = std::chrono::steady_clock::now();
  ATL_PROFILE_SCOPE_END(presentZone);
  {
    const auto toMs = [](auto dt) noexcept -> float {
      return static_cast<float>(std::chrono::duration<double, std::milli>(dt).count());
    };
    ++lastRenderStats_.frameIndex;
    lastRenderStats_.viewportWidth = currentExtent.width;
    lastRenderStats_.viewportHeight = currentExtent.height;
    lastRenderStats_.activePresentMode = presentation_ ? presentation_->metadata().presentMode : preferredPresentMode_;
    lastRenderStats_.submittedDrawItems = static_cast<std::uint32_t>(drawItems.size());
    lastRenderStats_.mainPassDraws = sceneEnd.stats.mainPassDrawCalls;
    lastRenderStats_.mainPassCulled = sceneEnd.stats.primaryCulled;
    lastRenderStats_.shadowPassDraws = sceneEnd.stats.shadowPassDrawCalls;
    lastRenderStats_.shadowPassCulled = sceneEnd.stats.shadowCasterCulled;
    lastRenderStats_.uiBatchCount = drawUi ? static_cast<std::uint32_t>(uiRenderHost_.batchCount()) : 0u;
    lastRenderStats_.hudCommandCount = drawHud ? static_cast<std::uint32_t>(hudHost_.commandCount()) : 0u;
    lastRenderStats_.activeDirectionalLights = frameLighting.directionalLightCount;
    lastRenderStats_.activePointLights = frameLighting.pointLightCount;
    lastRenderStats_.cpuFrameMs = toMs(presentEndTime - frameStartTime);
    lastRenderStats_.cpuRecordSubmitMs = toMs(submitEndTime - acquireEndTime);
    lastRenderStats_.presentWaitMs = toMs((acquireEndTime - acquireStartTime) + (presentEndTime - presentStartTime));
    lastRenderStats_.gpuTimingSupported = device_->supportsFrameGpuTiming();
    if (const auto gpuMs = device_->lastCompletedGpuFrameMs(); gpuMs.has_value()) {
      lastRenderStats_.gpuTimingValid = true;
      lastRenderStats_.gpuFrameMs = static_cast<float>(*gpuMs);
    } else {
      lastRenderStats_.gpuTimingValid = false;
      lastRenderStats_.gpuFrameMs = 0.0f;
    }
  }
  if (viewportVisibilityEnabled_ && !gameView) presentedVisibility_ = visibilityStamp();
  if (playtestFrame) settlePlaytest(*playtestFrame, presentOutcome);
}

std::string_view toString(OverlayAttachError error) noexcept {
  switch (error) {
    case OverlayAttachError::AlreadyAttached: return "an overlay is already attached";
    case OverlayAttachError::NoDevice: return "the application has no Device";
    case OverlayAttachError::ShaderLoadFailed: return "the overlay pass's SPIR-V could not be loaded";
    case OverlayAttachError::FontUploadFailed: return "the overlay's font atlas could not be uploaded";
  }
  return "unknown overlay error";
}

// Plan 0056 P6 (ADR-0108 D3): between frames. The font atlas is uploaded here,
// once, in a submission of its own; the Viewport target and the Pipeline wait
// for the first frame, which knows the presentation's format.
atlantis::Result<std::monostate, OverlayAttachError> RuntimeApplication::attachOverlay(
    FrameOverlay& overlay, const OverlayShaderPaths& shaders) {
  using ResultT = atlantis::Result<std::monostate, OverlayAttachError>;
  using atlantis::rhi::ResourceState;
  if (overlay_ != nullptr) return ResultT::Err(OverlayAttachError::AlreadyAttached);
  if (!device_) return ResultT::Err(OverlayAttachError::NoDevice);
  auto vertexSpirv = loadSpirvFile(std::string(shaders.vertexSpirvPath));
  auto fragmentSpirv = loadSpirvFile(std::string(shaders.fragmentSpirvPath));
  if (!vertexSpirv.has_value() || !fragmentSpirv.has_value()) return ResultT::Err(OverlayAttachError::ShaderLoadFailed);

  const FontAtlasPixels atlas = overlay.fontAtlas();
  const std::size_t atlasBytes = static_cast<std::size_t>(atlas.width) * atlas.height * 4;
  if (atlas.width == 0 || atlas.height == 0 || atlas.rgba.size() != atlasBytes) {
    return ResultT::Err(OverlayAttachError::FontUploadFailed);
  }
  auto texture = device_->createSampledTexture(
      {.extent = {atlas.width, atlas.height},
       .format = atlantis::rhi::SampledTextureFormat::Rgba8Unorm,
       .debugName = ATL_DEBUG_NAME("ui_font_atlas")});
  auto staging = device_->createBuffer(
      {.purpose = BufferPurpose::Staging, .sizeBytes = atlasBytes, .debugName = ATL_DEBUG_NAME("ui_font_staging")});
  // Device::submit() names a RenderTarget for its semaphores; an offscreen one
  // has none to wait on or signal.
  auto submitTarget = device_->createOffscreenTarget({.extent = {1, 1}, .debugName = ATL_DEBUG_NAME("ui_submit_target")});
  auto commandList = device_->createCommandList();
  auto fontSampler = device_->createSampler({.filter = atlantis::rhi::Filter::Linear,
                                             .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
                                             .debugName = ATL_DEBUG_NAME("ui_font_sampler")});
  // Nearest: the Viewport is drawn at its own size, texel for pixel.
  auto viewportSampler = device_->createSampler({.debugName = ATL_DEBUG_NAME("ui_viewport_sampler")});
  if (texture.isErr() || staging.isErr() || submitTarget.isErr() || commandList.isErr() || fontSampler.isErr() ||
      viewportSampler.isErr()) {
    return ResultT::Err(OverlayAttachError::FontUploadFailed);
  }
  std::memcpy(staging.value()->mappedData(), atlas.rgba.data(), atlasBytes);
  auto borrowedTarget = submitTarget.value()->acquireTarget();
  if (borrowedTarget.isErr()) return ResultT::Err(OverlayAttachError::FontUploadFailed);

  atlantis::render_graph::RenderGraphBuilder builder;
  const auto resource = builder.declareResource("overlay-font-upload");
  const auto pass = builder.declarePass("overlay-font-upload");
  builder.writes(pass, resource, ResourceState::TransferDestination);
  atlantis::rhi::Buffer& stagingBuffer = *staging.value();
  atlantis::rhi::SampledTexture& destination = *texture.value();
  builder.setExecute(pass, [&stagingBuffer, &destination](atlantis::rhi::CommandList& cmd) {
    cmd.copyBufferToTexture(stagingBuffer, destination);
  });
  auto compiled = builder.compile();
  if (compiled.isErr()) return ResultT::Err(OverlayAttachError::FontUploadFailed);
  atlantis::render_graph::execute(compiled.value(),
                                  {{.resource = compiled.value().resourceAt(0),
                                    .sampledTexture = &destination,
                                    .finalState = ResourceState::ShaderRead}},
                                  *commandList.value());
  auto submitted = device_->submit(std::move(commandList.value()), *borrowedTarget.value());
  if (submitted.isErr() || device_->waitIdle().isErr()) return ResultT::Err(OverlayAttachError::FontUploadFailed);

  overlayVertexSpirv_ = std::move(*vertexSpirv);
  overlayFragmentSpirv_ = std::move(*fragmentSpirv);
  overlayFontAtlas_ = std::move(texture.value());
  overlayFontSampler_ = std::move(fontSampler.value());
  overlayViewportSampler_ = std::move(viewportSampler.value());
  overlay_ = &overlay;
  return ResultT::Ok(std::monostate{});
}

void RuntimeApplication::detachOverlay() {
  if (overlay_ == nullptr) return;
  if (device_ && device_->waitIdle().isErr()) ATLANTIS_LOG_ERROR("waitIdle() failed while detaching the overlay");
  releaseOverlayResources();
  overlay_ = nullptr;
}

void RuntimeApplication::releaseOverlayResources() {
  overlayViewportTarget_.reset();  // the borrow, before its OffscreenTarget (ADR-0038)
  overlayViewport_.reset();
  overlayViewportFormat_.reset();
  overlayViewportExtent_ = Extent2D{};
  overlayIndexBuffer_.reset();
  overlayVertexBuffer_.reset();
  overlayPipeline_.reset();
  overlayPipelineFormat_.reset();
  overlayViewportSampler_.reset();
  overlayFontSampler_.reset();
  overlayFontAtlas_.reset();
  overlayVertexSpirv_.clear();
  overlayFragmentSpirv_.clear();
}

// Plan 0056 P7, place 2: the scene's extent is the overlay's Viewport size.
Extent2D RuntimeApplication::overlayViewportExtent() {
  const Extent2D wanted = overlay_->viewportExtent();
  const Extent2D extent{std::max(wanted.width, 1u), std::max(wanted.height, 1u)};
  const atlantis::rhi::Format format = presentation_ ? presentation_->metadata().format : headlessColorFormat_;
  if (!overlayViewport_ || !(overlayViewportExtent_ == extent) || overlayViewportFormat_ != format) {
    overlayViewportTarget_.reset();
    overlayViewport_.reset();
    auto created = device_->createOffscreenTarget(
        {.extent = extent, .format = format, .sampled = true, .debugName = ATL_DEBUG_NAME("ui_viewport")});
    ATLANTIS_CHECK_MSG(created.isOk(), "createOffscreenTarget() (the overlay's Viewport target) failed");
    overlayViewport_ = std::move(created.value());
    auto acquired = overlayViewport_->acquireTarget();
    ATLANTIS_CHECK_MSG(acquired.isOk(), "acquireTarget() (the overlay's Viewport target) failed");
    overlayViewportTarget_ = std::move(acquired.value());
    overlayViewportExtent_ = extent;
    overlayViewportFormat_ = format;
  }
  if (!overlayPipeline_ || overlayPipelineFormat_ != format) {
    overlayPipeline_.reset();
    auto pipeline = device_->createPipeline(
        {.vertexShader = {.spirvWords = overlayVertexSpirv_.data(), .wordCount = overlayVertexSpirv_.size()},
         .fragmentShader = {.spirvWords = overlayFragmentSpirv_.data(), .wordCount = overlayFragmentSpirv_.size()},
         .vertexInputLayout = atlantis::renderer::uiVertexInputLayout(),
         .colorFormat = format,
         .pushConstantSizeBytes = atlantis::renderer::kUiOverlayPushConstantSizeBytes,
         .sampledTextureBindingCount = atlantis::renderer::kUiOverlaySampledTextureBindingCount,
         .hasCameraUniformBinding = false,
         .hasDepthAttachment = false,
         .colorBlendMode = atlantis::rhi::ColorBlendMode::AlphaBlend,
         .debugName = ATL_DEBUG_NAME("pipeline:ui_overlay")});
    ATLANTIS_CHECK_MSG(pipeline.isOk(), "createPipeline() (the overlay pass) failed");
    overlayPipeline_ = std::move(pipeline.value());
    overlayPipelineFormat_ = format;
  }
  return extent;
}

// Plan 0056 P7, place 3: the scene's target is the Viewport target.
atlantis::rhi::RenderTarget& RuntimeApplication::overlayViewportTarget() { return *overlayViewportTarget_; }

// Plan 0062 P4, place 5 (ADR-0123 D1): the overlay's camera -- or, since Spec
// 0064 (ADR-0128 D1), the RuntimeControl's when no overlay supplies one -- in
// place of the active camera's world matrix and lens, only if the frame can
// use it, so client input never fails the lifecycle; exposure, fog and bloom
// stay the active camera's.
ActiveCameraInput RuntimeApplication::viewportFrameCamera(const ActiveCameraInput& active, unsigned* source) {
  std::optional<ViewportCameraOverride> supplied = overlay_ != nullptr ? overlay_->viewportCamera() : std::nullopt;
  const bool fromOverlay = supplied.has_value();
  if (!supplied.has_value()) supplied = controlCamera_;
  if (!supplied.has_value()) return active;
  bool usable = std::isfinite(supplied->fovYRadians) && std::isfinite(supplied->nearZ) &&
                std::isfinite(supplied->farZ) && supplied->fovYRadians > 0.0f && supplied->fovYRadians < 3.1415926f &&
                supplied->nearZ > 0.0f && supplied->farZ > supplied->nearZ;
  for (const float value : supplied->worldMatrix) usable = usable && std::isfinite(value);
  usable = usable && extractCameraMatrices(supplied->worldMatrix, supplied->fovYRadians, supplied->nearZ,
                                           supplied->farZ, 1.0f)
                         .isOk();
  if (!usable) {
    if (!overlayCameraRejectionLogged_) {
      ATLANTIS_LOG_ERROR("the overlay's Viewport camera is unusable -- drawing the scene's active camera");
      overlayCameraRejectionLogged_ = true;
    }
    return active;
  }
  overlayCameraRejectionLogged_ = false;
  if (source) *source = fromOverlay ? 2U : 1U;
  ActiveCameraInput substituted = active;
  substituted.worldMatrix = supplied->worldMatrix;
  substituted.camera.fovYRadians = supplied->fovYRadians;
  substituted.camera.nearZ = supplied->nearZ;
  substituted.camera.farZ = supplied->farZ;
  return substituted;
}

void RuntimeApplication::setControlViewportCamera(const std::optional<atlantis::connection::ViewportCamera>& camera) {
  if (!camera.has_value()) {
    controlCamera_.reset();
    return;
  }
  controlCamera_ = ViewportCameraOverride{camera->worldMatrix, camera->fovYRadians, camera->nearZ, camera->farZ};
}

std::optional<std::uint64_t> detail::PlaytestPresentation::record(PlaytestFrame drawn,
                                                                 rhi::PresentOutcome outcome) noexcept {
  if (outcome != rhi::PresentOutcome::Accepted || pending_ != drawn) return std::nullopt;
  pending_.reset();
  return ++marker_;
}

namespace {
bool usablePlaytestCamera(const connection::ViewportCamera& pose) {
  const auto finite = [](const auto& values) { return std::ranges::all_of(values, [](float v) { return std::isfinite(v); }); };
  if (!finite(pose.worldMatrix) || !std::isfinite(pose.fovYRadians) || pose.fovYRadians <= 0 ||
      pose.fovYRadians >= 3.1415926f || !std::isfinite(pose.nearZ) || !std::isfinite(pose.farZ) ||
      pose.nearZ <= 0 || pose.farZ <= pose.nearZ) return false;
  const auto matrices = extractCameraMatrices(pose.worldMatrix, pose.fovYRadians, pose.nearZ, pose.farZ, 1.0f);
  return matrices.isOk() && finite(matrices.value().view) && finite(matrices.value().projection);
}
}  // namespace

std::optional<connection::ViewportCamera> RuntimeApplication::playtestStart(
    std::optional<asset_system::EntityGuid> guid) const {
  if (!scene_) return std::nullopt;
  const auto entity = guid ? scene_->entities.find(*guid) : scene_->activeCamera;
  if (!entity || !scene_->world.isValid(*entity)) return std::nullopt;
  const auto camera = scene_->world.get<world::Camera>(*entity);
  const auto matrix = scene_->world.get<world::WorldMatrix>(*entity);
  if (camera.isErr() || matrix.isErr()) return std::nullopt;
  auto m = world::toColumnMajor(matrix.value());
  const float horizontal = std::hypot(m[8], m[10]);
  const float length = std::hypot(horizontal, m[9]);
  if (!std::isfinite(length) || length <= 1e-6f || horizontal / length <= 1e-6f) return std::nullopt;
  const float pitch = std::clamp(std::atan2(-m[9], horizontal), -1.5533430f, 1.5533430f);
  const float rx = m[10] / horizontal;
  const float rz = -m[8] / horizontal;
  const float cosine = std::cos(pitch);
  const float sine = std::sin(pitch);
  m = {rx, 0, rz, 0, -rz * sine, cosine, rx * sine, 0,
       -rz * cosine, -sine, rx * cosine, 0, m[12], m[13], m[14], 1};
  const auto& lens = camera.value();
  connection::ViewportCamera pose{m, lens.fovYRadians, lens.nearZ, lens.farZ};
  return usablePlaytestCamera(pose) ? std::optional{pose} : std::nullopt;
}

void RuntimeApplication::settlePlaytest(detail::PlaytestFrame drawn, rhi::PresentOutcome outcome) {
  const auto marker = playtestPresentation_.record(drawn, outcome);
  if (!marker || !playtest_) return;
  auto& lease = *playtest_;
  lease.status.marker = marker;
  if (drawn.game) {
    lease.status.phase = connection::PlaytestPhase::Playing;
    return;
  }
  lease.status.phase = connection::PlaytestPhase::Stopped;
  if (auto owner = playtestOwners_.find(lease.owner); owner != playtestOwners_.end()) {
    owner->second.terminal = lease.status;
  }
  playtest_.reset();
}

void RuntimeApplication::invalidatePlaytest() {
  if (playtest_) {
    if (auto owner = playtestOwners_.find(playtest_->owner); owner != playtestOwners_.end()) {
      playtest_->status.phase = connection::PlaytestPhase::Invalidated;
      playtest_->status.marker.reset();
      owner->second.terminal = playtest_->status;
    }
    playtest_.reset();
  }
  playtestPresentation_.invalidate();
}

void RuntimeApplication::forgetPlaytestView(std::uint64_t owner) {
  playtestOwners_.erase(owner);
  if (playtest_ && playtest_->owner == owner) {
    playtest_->status.phase = connection::PlaytestPhase::Stopping;
    playtestPresentation_.await({owner, playtest_->status.intent, playtest_->status.generation, false});
  }
}

connection::PlaytestResult RuntimeApplication::playtestView(const connection::PlaytestRequest& request,
                                                           std::uint64_t owner) {
  using namespace connection;
  using E = PlaytestError;
  using P = PlaytestPhase;
  using R = PlaytestResult;
  if (!hostedPlaytest_ || !scene_ || owner == 0) return R::Err(E::Unavailable);
  if (playtest_ && playtest_->status.generation != sceneGeneration_) invalidatePlaytest();
  auto existing = playtestOwners_.find(owner);
  const auto terminal = existing == playtestOwners_.end() ? std::nullopt : existing->second.terminal;
  const bool caller = playtest_ && playtest_->owner == owner;
  if (const auto* status = std::get_if<PlaytestStatusRequest>(&request)) {
    if (caller && (!status->intent || *status->intent == playtest_->status.intent))
      return R::Ok(playtest_->status);
    if (status->intent) {
      if (terminal && terminal->intent == *status->intent) return R::Ok(*terminal);
      return R::Err(E::StaleIntent);
    }
    PlaytestStatus availability{};
    if (playtest_) availability.phase = P::Busy;
    return R::Ok(availability);
  }
  if (const auto* begin = std::get_if<PlaytestBegin>(&request)) {
    auto& ownerState = playtestOwners_[owner];
    if (begin->intent == 0 || begin->intent <= ownerState.highWater) return R::Err(E::StaleIntent);
    ownerState.highWater = begin->intent;
    if (playtest_) return R::Err(E::Busy);
    if (begin->generation != sceneGeneration_) return R::Err(E::StaleProjection);
    if (!liveView_.lastSeenExtent || liveView_.lastSeenExtent->isZero()) return R::Err(E::Unavailable);
    const auto start = playtestStart(begin->start);
    if (!start) return R::Err(E::InvalidStart);
    playtest_.emplace(PlaytestLease{owner, {P::Starting, begin->intent, begin->generation, 0, {}, start}, *start});
    playtestPresentation_.await({owner, begin->intent, begin->generation, true});
    return R::Ok(playtest_->status);
  }
  if (const auto* end = std::get_if<PlaytestEnd>(&request)) {
    if (terminal && terminal->intent == end->intent) return R::Ok(*terminal);
    if (!playtest_) return R::Err(E::StaleIntent);
    if (!caller) return R::Err(E::NotOwner);
    auto& status = playtest_->status;
    if (status.intent != end->intent) return R::Err(E::StaleIntent);
    if (status.phase != P::Stopping) {
      status.phase = P::Stopping;
      status.marker.reset();
      playtestPresentation_.await({owner, status.intent, status.generation, false});
    }
    return R::Ok(status);
  }
  const auto& pose = std::get<PlaytestPose>(request);
  if (!playtest_) return R::Err(E::StaleIntent);
  if (!caller) return R::Err(E::NotOwner);
  auto& status = playtest_->status;
  if (status.intent != pose.intent || status.phase != P::Playing) return R::Err(E::StaleIntent);
  if (status.generation != pose.generation) return R::Err(E::StaleProjection);
  if (pose.sequence <= status.sequence) return R::Err(E::StalePose);
  auto proposed = playtest_->pose;
  proposed.worldMatrix = pose.camera.worldMatrix;
  if (pose.camera != proposed || !usablePlaytestCamera(proposed)) return R::Err(E::InvalidPose);
  playtest_->pose = proposed;
  status.sequence = pose.sequence;
  return R::Ok(status);
}

std::optional<ActiveCameraInput> RuntimeApplication::activeCameraPose() const {
  if (!scene_) return std::nullopt;
  return collectActiveCamera(*scene_);
}

connection::ViewportNavigationResult RuntimeApplication::viewportNavigation(
    std::span<const atlantis::asset_system::EntityGuid> targets) const {
  using connection::ViewportNavigationResult;
  using Error = connection::ViewportNavigationError;
  using world::access::AccessError;
  if (!connection::validViewportNavigationTargets(targets)) return ViewportNavigationResult::Err({Error::InvalidRequest});
  const auto active = activeCameraPose();
  if (!active) return ViewportNavigationResult::Err({Error::SceneCameraUnavailable});
  const auto& lens = active->camera;
  const auto finite = [](const auto& values) {
    return std::ranges::all_of(values, [](float value) { return std::isfinite(value); });
  };
  if (!finite(active->worldMatrix) || !std::isfinite(lens.fovYRadians) || lens.fovYRadians <= 0.0f ||
      lens.fovYRadians >= 3.1415926f || !std::isfinite(lens.nearZ) || !std::isfinite(lens.farZ) ||
      lens.nearZ <= 0.0f || lens.farZ <= lens.nearZ) {
    return ViewportNavigationResult::Err({Error::SceneCameraUnavailable});
  }
  const auto projection = extractCameraMatrices(active->worldMatrix, lens.fovYRadians, lens.nearZ, lens.farZ, 1.0f);
  if (projection.isErr() || !finite(projection.value().view) || !finite(projection.value().projection)) {
    return ViewportNavigationResult::Err({Error::SceneCameraUnavailable});
  }
  connection::ViewportNavigation result{
      sceneGeneration_, {active->worldMatrix, lens.fovYRadians, lens.nearZ, lens.farZ}, {}};
  result.bounds.reserve(targets.size());
  constexpr auto matrixType = schema::typeId("world::WorldMatrix");
  constexpr std::array columns{
      schema::fieldId("world::WorldMatrix", "column0"), schema::fieldId("world::WorldMatrix", "column1"),
      schema::fieldId("world::WorldMatrix", "column2"), schema::fieldId("world::WorldMatrix", "column3")};
  constexpr auto meshType = schema::typeId("world::Renderable");
  constexpr auto meshField = schema::fieldId("world::Renderable", "meshAsset");
  for (const auto& entity : targets) {
    if (!worldAccess_ || !worldAccess_->findEntity(entity)) {
      return ViewportNavigationResult::Err({Error::TargetUnavailable, entity});
    }
    const auto mesh = worldAccess_->getProperty({entity, meshType, meshField});
    const bool origin = mesh.isErr() && mesh.error() == AccessError::ComponentMissing;
    const auto* meshId = mesh.isOk() ? std::get_if<std::uint64_t>(&mesh.value()) : nullptr;
    const auto geometry = meshId == nullptr ? pickGeometry_.end() : pickGeometry_.find(asset_system::AssetId{*meshId});
    if (!origin && (geometry == pickGeometry_.end() || geometry->second.positions.empty())) {
      return ViewportNavigationResult::Err({Error::GeometryUnavailable, entity});
    }
    std::array<std::array<float, 4>, 4> matrix{};
    for (std::size_t column = 0; column < columns.size(); ++column) {
      const auto field = worldAccess_->getProperty({entity, matrixType, columns[column]});
      const auto* value = field.isOk() ? std::get_if<std::array<float, 4>>(&field.value()) : nullptr;
      if (!value || !finite(*value)) return ViewportNavigationResult::Err({Error::InvalidBounds, entity});
      matrix[column] = *value;
    }
    if (matrix[0][3] != 0.0f || matrix[1][3] != 0.0f || matrix[2][3] != 0.0f || matrix[3][3] != 1.0f) {
      return ViewportNavigationResult::Err({Error::InvalidBounds, entity});
    }
    const std::array<float, 3> translation{matrix[3][0], matrix[3][1], matrix[3][2]};
    if (origin) {
      result.bounds.push_back({entity, connection::ViewportBoundsKind::Origin, translation, translation});
      continue;
    }
    const auto& low = geometry->second.localMin;
    const auto& high = geometry->second.localMax;
    if (!finite(low) || !finite(high) || low[0] > high[0] || low[1] > high[1] || low[2] > high[2]) {
      return ViewportNavigationResult::Err({Error::InvalidBounds, entity});
    }
    connection::ViewportBounds bound{entity, connection::ViewportBoundsKind::Mesh};
    for (std::size_t axis = 0; axis < 3; ++axis) {
      double minimum = std::numeric_limits<double>::infinity();
      double maximum = -minimum;
      for (unsigned corner = 0; corner < 8; ++corner) {
        double coordinate = translation[axis];
        for (unsigned column = 0; column < 3; ++column) {
          const float point = (corner & (1u << column)) != 0 ? high[column] : low[column];
          coordinate += static_cast<double>(matrix[column][axis]) * point;
        }
        minimum = std::min(minimum, coordinate);
        maximum = std::max(maximum, coordinate);
      }
      constexpr float limit = std::numeric_limits<float>::max();
      if (minimum < -limit || maximum > limit) return ViewportNavigationResult::Err({Error::InvalidBounds, entity});
      bound.min[axis] = static_cast<float>(minimum);
      bound.max[axis] = static_cast<float>(maximum);
      if (bound.min[axis] > minimum) bound.min[axis] = std::nextafter(bound.min[axis], -limit);
      if (bound.max[axis] < maximum) bound.max[axis] = std::nextafter(bound.max[axis], limit);
    }
    result.bounds.push_back(bound);
  }
  return ViewportNavigationResult::Ok(std::move(result));
}

// Plan 0062 P3/P6 (ADR-0123 D2): through the World's operation boundary, so
// every addressable entity -- including those created since load -- is
// pickable at its current WorldMatrix.
//
// ADR-0123 D2's amendments (2026-10-25, 2026-10-26): the service picks what
// the frame draws. The frame's extraction skips a LitTextured- or
// PbrDirectLit-bound entity whose world matrix is degenerate
// (checkInvertibleNormalTransform(), ADR-0134 D2), so such an entity is not
// pickable either: the same predicate, under the same condition. Every other
// entity -- non-uniformly scaled, sheared, unlit or material-less included --
// is picked.
std::vector<detail::PickInstance> RuntimeApplication::pickInstances(bool alignment, bool useVisibility) const {
  if (!scene_ || !worldAccess_ || pickGeometry_.empty()) return {};
  auto instances = detail::collectPickInstances(*worldAccess_, *scene_);
  if (!inactiveEntities_.empty()) {
    std::erase_if(instances, [this](const detail::PickInstance& instance) { return isEntityGuidInactive(instance.entity); });
  }
  if (useVisibility && visibility_) {
    std::erase_if(instances, [this](const detail::PickInstance& instance) { return !viewportPickable(instance.entity); });
  }
  // erase_if predicates cannot modify their element. Only an explicit face
  // read asks for the extra material proof.
  if (alignment) {
    for (auto& instance : instances) {
      const auto material = detail::renderableMaterial(*worldAccess_, instance.entity);
      if (!material) {
        instance.opaqueForAlignment = static_cast<bool>(fallbackMaterial_);
        continue;
      }
      const auto it = materialDataMap_.find(*material);
      instance.opaqueForAlignment = it != materialDataMap_.end() &&
          it->second.alphaMode == asset_system::MaterialAlphaMode::Opaque;
    }
  }
  std::erase_if(instances, [this](const detail::PickInstance& instance) {
    return !pickTransformUsable(detail::renderableMaterial(*worldAccess_, instance.entity), instance.worldMatrix);
  });
  return instances;
}

bool RuntimeApplication::pickTransformUsable(std::optional<asset_system::AssetId> material,
    const std::array<float, 16>& matrix) const {
  if (!material) return true;
  const auto data = materialDataMap_.find(*material);
  if (data == materialDataMap_.end()) return true;
  const auto kind = data->second.kind;
  return (kind != asset_system::MaterialKind::LitTextured &&
          kind != asset_system::MaterialKind::PbrDirectLit) || checkInvertibleNormalTransform(matrix).isOk();
}

std::optional<PickHit> RuntimeApplication::pickRenderable(const PickRay& ray) const {
  return detail::pickNearest(pickInstances(false), pickGeometry_, ray);
}

connection::MaterialBindingPickResult RuntimeApplication::pickMaterialBinding(
    const connection::MaterialBindingPickRequest& request, const asset_system::AssetCatalog* catalog) const {
  return pickMaterialBindingWithAlphaMode(request, catalog, asset_system::MaterialAlphaMode::Opaque);
}

connection::MaterialBindingPickResult RuntimeApplication::pickMaterialBindingWithAlphaMode(
    const connection::MaterialBindingPickRequest& request, const asset_system::AssetCatalog* catalog,
    asset_system::MaterialAlphaMode mode) const {
  using R = connection::MaterialBindingPickResult;
  using E = connection::MaterialBindingPickError;
  if (!connection::validMaterialBindingPick(request)) return R::Err(E::InvalidRequest);
  if (!scene_ || !worldAccess_ || !catalog) return R::Err(E::Unavailable);
  if (request.sceneGeneration != sceneGeneration_) return R::Err(E::StaleGeneration);
  if (request.viewport) {
    if (!viewportVisibilityEnabled_) return R::Err(E::Unavailable);
    if (*request.viewport != visibilityStamp()) return R::Err(E::StaleViewport);
    if (presentedVisibility_ != *request.viewport) return R::Err(E::NotPresented);
    if (visibility_) return R::Err(E::ActivePolicy);
  }
  if (!pickGeometryRetained_) return R::Err(E::NoGeometry);
  const auto hit = detail::pickMaterialSurface(pickInstances(false), pickGeometry_, request);
  if (hit.isErr()) return R::Err(hit.error());
  const auto meshId = detail::renderableMesh(*worldAccess_, hit.value().entity);
  const auto materialId = detail::renderableMaterial(*worldAccess_, hit.value().entity);
  if (!meshId || !materialId) return R::Err(E::UnsupportedBinding);
  const auto geom = pickGeometry_.find(*meshId);
  const auto data = materialDataMap_.find(*materialId);
  const auto* mesh = catalog->find(*meshId);
  const auto* material = catalog->find(*materialId);
  if (geom == pickGeometry_.end() || !mesh || mesh->type != asset_system::CatalogAssetType::Mesh ||
      mesh->guid != geom->second.assetGuid || !material || material->type != asset_system::CatalogAssetType::Material ||
      data == materialDataMap_.end() || !materialResourceMap_.contains(*materialId) ||
      data->second.kind != asset_system::MaterialKind::PbrDirectLit ||
      data->second.alphaMode != mode)
    return R::Err(E::UnsupportedBinding);
  return R::Ok({sceneGeneration_, request.viewport, hit.value().entity, mesh->guid, material->guid, hit.value().distance});
}

connection::AlignmentFacesResult RuntimeApplication::pickAlignmentFaces(std::span<const connection::Ray> rays) const {
  using R = connection::AlignmentFacesResult;
  using E = connection::AlignmentFaceError;
  if (rays.empty() || rays.size() > connection::kAlignmentRayLimit ||
      !std::ranges::all_of(rays, connection::validAlignmentRay)) return R::Err({E::InvalidRequest});
  if (!pickGeometryRetained_) return R::Err({E::NoGeometry});
  const auto instances = pickInstances(true);
  connection::AlignmentFaces out{sceneGeneration(), {}};
  for (std::uint32_t i = 0; i < rays.size(); ++i) {
    auto face = detail::pickAlignmentFace(instances, pickGeometry_, rays[i]);
    if (face.isErr()) return R::Err({face.error(), i});
    out.faces.push_back(std::move(face.value()));
  }
  return R::Ok(std::move(out));
}

connection::ViewportStamp RuntimeApplication::visibilityStamp() const noexcept {
  return {sceneGeneration_, visibilityRevision_};
}

std::optional<connection::ViewportVisibilityError> RuntimeApplication::checkVisibilityStamp(
    connection::ViewportStamp stamp) const {
  using E = connection::ViewportVisibilityError;
  if (!viewportVisibilityEnabled_ || !scene_) return E::Unavailable;
  if (stamp.sceneGeneration != sceneGeneration_) return E::StaleGeneration;
  if (stamp.revision != visibilityRevision_) return E::StaleRevision;
  return std::nullopt;
}

connection::ViewportVisibilityResult RuntimeApplication::viewportVisibility() const {
  using R = connection::ViewportVisibilityResult;
  if (const auto error = checkVisibilityStamp(visibilityStamp())) return R::Err({*error});
  return R::Ok({visibilityStamp(), presentedVisibility_ == visibilityStamp(),
      visibility_ ? connection::ViewportOwner::Caller : connection::ViewportOwner::None,
      visibility_ ? std::optional{visibility_->policy} : std::nullopt});
}

connection::ViewportVisibilityResult RuntimeApplication::setViewportVisibility(
    connection::ViewportStamp stamp, std::optional<connection::ViewportPolicy> policy) {
  using R = connection::ViewportVisibilityResult;
  using E = connection::ViewportVisibilityError;
  if (const auto error = checkVisibilityStamp(stamp)) return R::Err({*error});
  if (!policy) {
    clearViewportVisibility();
    return viewportVisibility();
  }
  if (const auto error = connection::validateViewportPolicy(*policy)) return R::Err({*error});
  ResolvedVisibility next{std::move(*policy), {}, {}, {}};
  const auto resolve = [this](const connection::ViewportMembers& members, VisibilityHandles& out) {
    for (const auto& guid : members) {
      const auto id = scene_->entities.find(guid);
      if (!id || !scene_->world.isValid(*id)) return false;
      out.emplace(id->index(), *id);
    }
    return true;
  };
  if (!resolve(next.policy.hidden, next.hidden) || !resolve(next.policy.locked, next.locked) ||
      (next.policy.isolated && !resolve(*next.policy.isolated, next.isolated.emplace())))
    return R::Err({E::UnknownMember});
  visibility_ = std::move(next);
  ++visibilityRevision_;
  return viewportVisibility();
}

void RuntimeApplication::clearViewportVisibility() {
  if (!visibility_) return;
  visibility_.reset();
  ++visibilityRevision_;
}

bool RuntimeApplication::filteredViewportDraw() const noexcept {
  return visibility_ && (!visibility_->hidden.empty() || visibility_->isolated);
}

namespace {
bool containsViewportHandle(const auto& set, atlantis::world::ecs::EntityId entity) {
  const auto it = set.find(entity.index());
  return it != set.end() && it->second == entity;
}
}

bool RuntimeApplication::viewportVisible(atlantis::world::ecs::EntityId entity) const {
  return !visibility_ || (!containsViewportHandle(visibility_->hidden, entity) &&
      (!visibility_->isolated || containsViewportHandle(*visibility_->isolated, entity)));
}

bool RuntimeApplication::viewportPickable(const asset_system::EntityGuid& guid) const {
  if (!visibility_) return true;
  const auto baked = scene_->entities.find(guid);
  if (!baked || !scene_->world.isValid(*baked)) return !visibility_->isolated;
  return viewportVisible(*baked) && !containsViewportHandle(visibility_->locked, *baked);
}

connection::ViewportPickResult RuntimeApplication::pickViewport(connection::ViewportStamp stamp,
    connection::ViewportPickKind kind, std::span<const connection::Ray> rays) const {
  using R = connection::ViewportPickResult;
  using E = connection::ViewportVisibilityError;
  if (const auto error = checkVisibilityStamp(stamp)) return R::Err({*error});
  const bool alignment = kind == connection::ViewportPickKind::Alignment;
  if (rays.empty() || rays.size() > (alignment ? connection::kAlignmentRayLimit : 1) ||
      !std::ranges::all_of(rays, connection::validAlignmentRay)) return R::Err({E::InvalidRequest});
  if (presentedVisibility_ != stamp) return R::Err({E::NotPresented});
  const auto instances = pickInstances(alignment, true);
  if (!alignment) {
    const auto hit = detail::pickNearest(instances, pickGeometry_, PickRay{rays[0].origin, rays[0].direction});
    return R::Ok({stamp, hit ? std::optional{connection::RayHit{hit->entity, hit->distance}} : std::nullopt});
  }
  connection::AlignmentFaces evidence{stamp.sceneGeneration, {}};
  for (std::uint32_t i = 0; i < rays.size(); ++i) {
    auto face = detail::pickAlignmentFace(instances, pickGeometry_, rays[i]);
    if (face.isErr()) return R::Err({E::FaceRefused, connection::AlignmentFaceFailure{face.error(), i}});
    evidence.faces.push_back(std::move(face.value()));
  }
  return R::Ok({stamp, std::move(evidence)});
}

connection::ViewportRectangleResult RuntimeApplication::pickViewportRectangle(
    const connection::ViewportRectangleRequest& request) {
  using R = connection::ViewportRectangleResult;
  using E = connection::ViewportVisibilityError;
  if (!request.valid() ||
      extractCameraMatrices(request.camera.worldMatrix, request.camera.fovYRadians, request.camera.nearZ,
                            request.camera.farZ, 1.0f).isErr()) return R::Err({E::InvalidRequest});
  if (const auto error = checkVisibilityStamp(request.stamp)) return R::Err({*error});
  if (presentedVisibility_ != request.stamp) return R::Err({E::NotPresented});
  if (!pickGeometryRetained_) return R::Err({E::NoGeometry});
  const auto active = collectActiveCamera(*scene_);
  if (!active || !liveView_.lastSeenExtent || liveView_.lastSeenExtent->width != request.width ||
      liveView_.lastSeenExtent->height != request.height) return R::Err({E::StaleView});
  const auto effective = (overlay_ || controlCamera_) ? viewportFrameCamera(*active) : *active;
  const auto& lens = effective.camera;
  if (connection::ViewportCamera{effective.worldMatrix, lens.fovYRadians, lens.nearZ, lens.farZ} != request.camera)
    return R::Err({E::StaleView});
  const auto matrices = extractCameraMatrices(effective.worldMatrix, lens.fovYRadians, lens.nearZ, lens.farZ,
      static_cast<float>(request.width) / static_cast<float>(request.height));
  if (matrices.isErr()) return R::Err({E::StaleView});
  const auto entries = scene_->entities.entries();
  if (entries.size() > connection::kViewportRectangleScanLimit) return R::Err({E::ScanBudgetExceeded});
  connection::ViewportRectanglePick result{request, {}};
  const auto& [view, projection] = matrices.value();
  for (const auto& [guid, entity] : entries) {
    if (!scene_->world.isValid(entity) || isEntityInactive(entity) || !viewportPickable(guid)) continue;
    const auto renderable = scene_->world.get<world::Renderable>(entity);
    if (renderable.isErr()) continue;
    const auto geometry = pickGeometry_.find(renderable.value().meshAsset);
    if (geometry == pickGeometry_.end()) continue;
    const auto matrix = scene_->world.get<world::WorldMatrix>(entity);
    if (matrix.isErr()) continue;
    const auto worldMatrix = world::toColumnMajor(matrix.value());
    if (!pickTransformUsable(renderable.value().materialAsset, worldMatrix) ||
        !detail::rectangleContainsMeshCenter(geometry->second, worldMatrix, view, projection, request)) continue;
    if (result.nodes.size() == connection::kViewportRectangleMatchLimit) return R::Err({E::TooManyMatches});
    result.nodes.push_back(guid);
  }
  return R::Ok(std::move(result));
}

std::optional<LocalBounds> RuntimeApplication::renderableLocalBounds(
    const atlantis::asset_system::EntityGuid& entity) const {
  if (!worldAccess_.has_value()) return std::nullopt;
  const std::optional<atlantis::asset_system::AssetId> mesh = detail::renderableMesh(*worldAccess_, entity);
  if (!mesh.has_value()) return std::nullopt;
  const auto it = pickGeometry_.find(*mesh);
  if (it == pickGeometry_.end() || it->second.positions.empty()) return std::nullopt;
  return LocalBounds{it->second.localMin, it->second.localMax};
}

// Plan 0056 P7, place 4: the overlay's UI into the swapchain image, sampling
// the Viewport target the scene was just drawn into (left in ShaderRead), and
// leaving the swapchain image ready to present. The vertex and index buffers
// grow (doubling) to the list; this frame's acquire drained the GPU work that
// last read them.
void RuntimeApplication::drawOverlayInto(atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target) {
  const atlantis::renderer::UiDrawList& list = overlay_->drawList();
  const auto grow = [this](std::unique_ptr<atlantis::rhi::Buffer>& buffer, BufferPurpose purpose, std::size_t bytes) {
    if (buffer && buffer->sizeBytes() >= bytes) return;
    std::size_t size = buffer ? buffer->sizeBytes() : std::size_t{64 * 1024};
    while (size < bytes) size *= 2;
    buffer.reset();
    auto created = device_->createBuffer(
        {.purpose = purpose,
         .sizeBytes = size,
         .indexType = atlantis::rhi::IndexType::Uint32,
         .debugName = ATL_DEBUG_NAME(purpose == BufferPurpose::Vertex ? "ui_vertices" : "ui_indices")});
    ATLANTIS_CHECK_MSG(created.isOk(), "createBuffer() (the overlay's geometry) failed");
    buffer = std::move(created.value());
  };
  grow(overlayVertexBuffer_, BufferPurpose::Vertex, atlantis::renderer::uiVertexBytes(list));
  grow(overlayIndexBuffer_, BufferPurpose::Index, atlantis::renderer::uiIndexBytes(list));
  const atlantis::renderer::UiOverlayResources resources{
      *overlayPipeline_, *overlayVertexBuffer_, *overlayIndexBuffer_, *overlayFontAtlas_, *overlayFontSampler_,
      *overlayViewportTarget_, *overlayViewportSampler_,
      renderer::SceneRenderPipeline::isSrgbFormat(target.format())};
  const atlantis::rhi::ResourceState overlayFinalState =
      headlessOffscreen_ ? atlantis::rhi::ResourceState::TransferSource : atlantis::rhi::ResourceState::PresentSource;
  renderPipeline_->renderer().drawOverlay(commandList, target, overlayFinalState, list, resources);
}

// Plan 0066 P4 (ADR-0132 D4; J11): only where the shaders are; nothing loads
// until a frame has an overlay to draw.
void RuntimeApplication::enableViewportOverlay(ViewportOverlayShaderPaths paths) {
  viewportOverlayShaders_ = std::move(paths);
}

void RuntimeApplication::setViewportOverlay(const std::optional<atlantis::connection::ViewportOverlay>& overlay) {
  viewportOverlay_ = overlay;
}

// Plan 0066 P4 (J11): the shaders are loaded, and the format-independent
// resources created, at the first call; the colour pipelines follow `format`
// (rebuilt when it changes, as the UI overlay's do). Any failure is logged
// once and the overlay is never drawn again -- the frame itself carries on.
bool RuntimeApplication::viewportOverlayPipelinesFor(atlantis::rhi::Format format) {
  using atlantis::rhi::ColorBlendMode;
  if (viewportOverlayFailed_) return false;
  const auto fail = [this](std::string_view why) {
    ATLANTIS_LOG_ERROR("the Viewport overlay cannot be drawn: {}", why);
    viewportOverlayFailed_ = true;
    return false;
  };
  if (!viewportOverlayShaders_.has_value()) return fail("no shaders were given (enableViewportOverlay())");
  const auto pipeline = [this](const std::vector<std::uint32_t>& vertex, const std::vector<std::uint32_t>& fragment,
                               const VertexInputLayout& layout, atlantis::rhi::Format colorFormat,
                               std::size_t pushConstantBytes, bool cameraUniform, std::uint32_t sampledTextures,
                               bool depthAttachment, ColorBlendMode blend,
                               std::string_view debugName) -> std::unique_ptr<atlantis::rhi::Pipeline> {
    auto created = device_->createPipeline({.vertexShader = {.spirvWords = vertex.data(), .wordCount = vertex.size()},
                                            .fragmentShader = {.spirvWords = fragment.data(), .wordCount = fragment.size()},
                                            .vertexInputLayout = layout,
                                            .colorFormat = colorFormat,
                                            .depthFormat = DepthFormat::D32Sfloat,
                                            .pushConstantSizeBytes = pushConstantBytes,
                                            .sampledTextureBindingCount = sampledTextures,
                                            .hasCameraUniformBinding = cameraUniform,
                                            .hasDepthAttachment = depthAttachment,
                                            .depthWriteEnabled = false,
                                            .colorBlendMode = blend,
                                            .debugName = debugName});
    if (created.isErr()) return nullptr;
    return std::move(created.value());
  };

  if (!viewportOverlaySpirv_.has_value()) {
    const ViewportOverlayShaderPaths& paths = *viewportOverlayShaders_;
    const auto load = [](const std::string& directory, const char* file) {
      return loadSpirvFile(directory + "/" + file);
    };
    auto primitivesVertex = load(paths.primitivesDirectory, "viewport_overlay.vert.spv");
    auto primitivesFragment = load(paths.primitivesDirectory, "viewport_overlay.frag.spv");
    auto maskVertex = load(paths.maskDirectory, "selection_mask.vert.spv");
    auto maskFragment = load(paths.maskDirectory, "selection_mask.frag.spv");
    auto outlineVertex = load(paths.outlineDirectory, "selection_outline.vert.spv");
    auto outlineFragment = load(paths.outlineDirectory, "selection_outline.frag.spv");
    if (!primitivesVertex || !primitivesFragment || !maskVertex || !maskFragment || !outlineVertex || !outlineFragment) {
      return fail("a shader file is missing or malformed");
    }
    viewportOverlaySpirv_ = ViewportOverlaySpirv{std::move(*primitivesVertex), std::move(*primitivesFragment),
                                                 std::move(*maskVertex),       std::move(*maskFragment),
                                                 std::move(*outlineVertex),    std::move(*outlineFragment)};

    // The mask has its own format, so its pipeline never follows the target's.
    selectionMaskPipeline_ = pipeline(viewportOverlaySpirv_->maskVertex, viewportOverlaySpirv_->maskFragment,
                                      meshPositionVertexLayout_, atlantis::rhi::Format::Rgba8Unorm, sizeof(float) * 16,
                                      true, 0, false, ColorBlendMode::Disabled, ATL_DEBUG_NAME("pipeline:selection_mask"));
    auto camera = device_->createBuffer({.purpose = BufferPurpose::Uniform,
                                         .sizeBytes = atlantis::renderer::kViewportOverlayCameraSizeBytes,
                                         .debugName = ATL_DEBUG_NAME("viewport_overlay_camera")});
    auto sampler = device_->createSampler({.debugName = ATL_DEBUG_NAME("selection_mask_sampler")});
    if (!selectionMaskPipeline_ || camera.isErr() || sampler.isErr()) {
      return fail("creating the selection mask's pipeline, the camera buffer or the sampler failed");
    }
    viewportOverlayCameraBuffer_ = std::move(camera.value());
    selectionMaskSampler_ = std::move(sampler.value());
  }

  if (viewportOverlayPipelineFormat_ == format) return true;
  viewportOverlayTestedPipeline_.reset();
  viewportOverlayOnTopPipeline_.reset();
  selectionOutlinePipeline_.reset();
  viewportOverlayPipelineFormat_.reset();
  const VertexInputLayout primitives = atlantis::renderer::viewportOverlayVertexInputLayout();
  const VertexInputLayout fullscreenTriangle{
      .strideBytes = sizeof(float) * 2,
      .attributes = {{.location = 0, .offsetBytes = 0, .format = atlantis::rhi::VertexAttributeFormat::Float2}}};
  viewportOverlayTestedPipeline_ =
      pipeline(viewportOverlaySpirv_->primitivesVertex, viewportOverlaySpirv_->primitivesFragment, primitives, format,
               atlantis::renderer::kViewportOverlayPushConstantSizeBytes, true, 0, true, ColorBlendMode::AlphaBlend,
               ATL_DEBUG_NAME("pipeline:viewport_overlay_tested"));
  viewportOverlayOnTopPipeline_ =
      pipeline(viewportOverlaySpirv_->primitivesVertex, viewportOverlaySpirv_->primitivesFragment, primitives, format,
               atlantis::renderer::kViewportOverlayPushConstantSizeBytes, true, 0, false, ColorBlendMode::AlphaBlend,
               ATL_DEBUG_NAME("pipeline:viewport_overlay_on_top"));
  selectionOutlinePipeline_ =
      pipeline(viewportOverlaySpirv_->outlineVertex, viewportOverlaySpirv_->outlineFragment, fullscreenTriangle, format,
               atlantis::renderer::kSelectionOutlinePushConstantSizeBytes, false, 1, false, ColorBlendMode::Disabled,
               ATL_DEBUG_NAME("pipeline:selection_outline"));
  if (!viewportOverlayTestedPipeline_ || !viewportOverlayOnTopPipeline_ || !selectionOutlinePipeline_) {
    return fail("creating the overlay's pipelines for the target's format failed");
  }
  viewportOverlayPipelineFormat_ = format;
  return true;
}

// Plan 0066 P4 (ADR-0132 D4): the control value as the Renderer's list. The
// selection is resolved through the bake's GUID map at each entity's current
// WorldMatrix; an unknown, destroyed or non-Renderable entity (or one whose
// mesh is not loaded) is skipped without a word -- a selection goes stale
// between frames (Spec 0066 R4).
std::optional<atlantis::renderer::ViewportOverlayDrawList> RuntimeApplication::viewportOverlayDrawList(
    const atlantis::connection::ViewportOverlay& overlay, atlantis::rhi::Format format, bool useVisibility) {
  using atlantis::renderer::ViewportOverlayDepth;
  if (overlay.selection.empty() && overlay.groups.empty()) return std::nullopt;
  if (!viewportOverlayPipelinesFor(format)) return std::nullopt;
  const auto color = [](const atlantis::connection::OverlayColor& c) { return std::array<float, 4>{c.r, c.g, c.b, c.a}; };
  const auto depth = [](atlantis::connection::OverlayDepth d) {
    return d == atlantis::connection::OverlayDepth::OnTop ? ViewportOverlayDepth::OnTop : ViewportOverlayDepth::Tested;
  };
  atlantis::renderer::ViewportOverlayDrawList list;
  for (const atlantis::connection::OverlayGroup& group : overlay.groups) {
    atlantis::renderer::ViewportOverlayAnchor anchor;
    if (group.anchor.has_value()) anchor = {group.anchor->position, group.anchor->pixelsPerUnit};
    for (const auto& s : group.segments) list.addSegment(s.a, s.b, color(s.color), depth(s.depth), s.widthPixels, anchor);
    for (const auto& t : group.triangles) list.addTriangle(t.a, t.b, t.c, color(t.color), depth(t.depth), anchor);
    for (const auto& p : group.points) list.addPoint(p.p, color(p.color), depth(p.depth), p.sizePixels, anchor);
  }
  if (scene_) {
    for (const atlantis::asset_system::EntityGuid& guid : overlay.selection) {
      const std::optional<atlantis::world::ecs::EntityId> entity = scene_->entities.find(guid);
      if (!entity.has_value() || !scene_->world.isValid(*entity) || isEntityInactive(*entity) ||
          (useVisibility && !viewportVisible(*entity))) continue;
      const auto renderable = scene_->world.get<atlantis::world::Renderable>(*entity);
      const auto worldMatrix = scene_->world.get<atlantis::world::WorldMatrix>(*entity);
      if (renderable.isErr() || worldMatrix.isErr()) continue;
      const auto mesh = meshResourceMap_.find(renderable.value().meshAsset);
      if (mesh == meshResourceMap_.end()) continue;
      list.selection.push_back(DrawItem{.mesh = &mesh->second,
                                        .material = nullptr,
                                        .objectToWorld = atlantis::world::toColumnMajor(worldMatrix.value())});
    }
  }
  if (list.empty()) return std::nullopt;
  return list;
}

// Plan 0066 P4 (ADR-0133 D5): the geometry buffers grow (doubling) to the list,
// and the mask follows the target's extent; the Renderer records the passes.
atlantis::renderer::FrameEndStates RuntimeApplication::drawViewportOverlayInto(
    atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target,
    atlantis::renderer::FrameEndStates sceneEnd, atlantis::rhi::ResourceState finalState,
    const CameraMatrices& camera, const atlantis::renderer::ViewportOverlayDrawList& list,
    rhi::Texture* capturedDepth) {
  const auto grow = [this](std::unique_ptr<atlantis::rhi::Buffer>& buffer, BufferPurpose purpose, std::size_t bytes) {
    if (buffer && buffer->sizeBytes() >= bytes) return;
    std::size_t size = buffer ? buffer->sizeBytes() : std::size_t{64 * 1024};
    while (size < bytes) size *= 2;
    buffer.reset();
    auto created = device_->createBuffer(
        {.purpose = purpose,
         .sizeBytes = size,
         .indexType = atlantis::rhi::IndexType::Uint32,
         .debugName = ATL_DEBUG_NAME(purpose == BufferPurpose::Vertex ? "viewport_overlay_vertices"
                                                                       : "viewport_overlay_indices")});
    ATLANTIS_CHECK_MSG(created.isOk(), "createBuffer() (the Viewport overlay's geometry) failed");
    buffer = std::move(created.value());
  };
  grow(viewportOverlayVertexBuffer_, BufferPurpose::Vertex, atlantis::renderer::viewportOverlayVertexBytes(list));
  grow(viewportOverlayIndexBuffer_, BufferPurpose::Index, atlantis::renderer::viewportOverlayIndexBytes(list));
  const Extent2D extent = target.extent();
  if (!selectionMask_ || !(selectionMaskExtent_ == extent)) {
    selectionMaskTarget_.reset();  // the borrow, before its OffscreenTarget (ADR-0038)
    selectionMask_.reset();
    auto created = device_->createOffscreenTarget({.extent = extent,
                                                   .format = atlantis::rhi::Format::Rgba8Unorm,
                                                   .sampled = true,
                                                   .debugName = ATL_DEBUG_NAME("selection_mask")});
    ATLANTIS_CHECK_MSG(created.isOk(), "createOffscreenTarget() (the selection mask) failed");
    selectionMask_ = std::move(created.value());
    auto acquired = selectionMask_->acquireTarget();
    ATLANTIS_CHECK_MSG(acquired.isOk(), "acquireTarget() (the selection mask) failed");
    selectionMaskTarget_ = std::move(acquired.value());
    selectionMaskExtent_ = extent;
  }
  const atlantis::renderer::ViewportOverlayResources resources{
      *viewportOverlayTestedPipeline_, *viewportOverlayOnTopPipeline_, *selectionMaskPipeline_,
      *selectionOutlinePipeline_, *viewportOverlayCameraBuffer_, *viewportOverlayVertexBuffer_,
      *viewportOverlayIndexBuffer_, renderPipeline_->fullscreenTriangleVertexBuffer(),
      renderPipeline_->fullscreenTriangleIndexBuffer(), *selectionMaskTarget_, *selectionMaskSampler_,
      renderer::SceneRenderPipeline::isSrgbFormat(target.format())};
  return renderPipeline_->renderer().drawViewportOverlay(
      commandList, target, capturedDepth ? *capturedDepth : *liveView_.depthTexture, sceneEnd, finalState,
      atlantis::renderer::ViewportOverlayCamera{camera.view, camera.projection}, list, resources);
}

void RuntimeApplication::releaseViewportOverlayResources() {
  selectionMaskTarget_.reset();  // the borrow, before its OffscreenTarget (ADR-0038)
  selectionMask_.reset();
  selectionMaskExtent_ = Extent2D{};
  selectionMaskSampler_.reset();
  viewportOverlayIndexBuffer_.reset();
  viewportOverlayVertexBuffer_.reset();
  viewportOverlayCameraBuffer_.reset();
  selectionOutlinePipeline_.reset();
  selectionMaskPipeline_.reset();
  viewportOverlayOnTopPipeline_.reset();
  viewportOverlayTestedPipeline_.reset();
  viewportOverlayPipelineFormat_.reset();
  viewportOverlaySpirv_.reset();
}

RuntimeExitReason RuntimeApplication::shutdown() {
  if (lifecycle_.state() == RuntimeLifecycleState::ShutDown) {
    return lastExitReason_;  // idempotent
  }
  bool hadFailure = (lifecycle_.state() == RuntimeLifecycleState::Failed);
  lifecycle_.beginShutdown();

  // Join background async asset decode & GI scroller workers before waitIdle() and GPU teardown (Spec 0232 / 0270).
  diffuseGiScroller_.reset();
  diffuseGiExtraMeshes_.clear();
  diffuseGiTexColorCache_.clear();
  diffuseGiSyncScratch_.clear();
  diffuseGiSeenScratch_.clear();
  if (asyncAssetLoader_) {
    asyncAssetLoader_->stop();
    asyncAssetLoader_.reset();
  }
  asyncRequests_.clear();
  dynamicMeshPins_.clear();
  lodMeshPins_.clear();
  dynamicMaterialPins_.clear();
  dynamicTexturePins_.clear();
  preloadedScenes_.clear();

  // Frames and between-frame capture/preview work require a Running
  // application. Drain outstanding submissions before releasing their resources.
  if (device_ && (lifecycle_.hasEverRun() || incompleteEnvironmentUpload_)) {
    auto result = device_->waitIdle();
    if (result.isErr()) {
      ATLANTIS_LOG_ERROR("waitIdle() failed during shutdown");
      if ((incompleteRenderLook_ || incompleteEnvironmentUpload_) && result.error() != rhi::SubmitError::DeviceLost) {
        ATLANTIS_LOG_ERROR("a capture or environment upload is still unsettled; abandoning this Runtime");
        std::quick_exit(EXIT_FAILURE);
      }
      hadFailure = true;  // a wait that cannot complete cleanly is itself an unrecoverable
                           // condition for this run; teardown proceeds regardless.
    }
  }

  incompleteMeshPreview_.reset();  // Spec 0091 R3: after the terminal drain, before Device teardown.
  incompleteRenderLook_.reset();  // ADR-0192: after completion or confirmed device loss.
  incompleteLookLutUpload_.reset();
  incompleteEnvironmentUpload_.reset();  // ADR-0196: same terminal drain requirement.

  // Plan 0018 Section P10: explicit clear, texture/sampler-before-
  // material order (D9) -- material_.reset()'s own former single line
  // widens to four, in this exact order, matching
  // meshResourceMap_.clear()'s own existing explicit-clear precedent.
  // Plan 0024 Milestone 6: widened again with every new HDR-related
  // member, each reset in the exact reverse order of its own
  // declaration (runtime_application.h) -- the same, no-new-rule
  // discipline this whole sequence already follows.
  // Plan 0056 P6: an attached overlay's resources first (detachOverlay()
  // waits again, harmlessly, and is a no-op without one).
  detachOverlay();
  // Plan 0066 P4: the Viewport overlay's resources, before the meshes and the Device.
  releaseViewportOverlayResources();
  captureAmbientOcclusion_.retire();
  if (renderPipeline_) {
    renderPipeline_->retireView(liveView_);
    renderPipeline_->shutdown();
    renderPipeline_.reset();
  } else {
    liveView_.retire();
  }
  lookLutTexture_.reset();
  fallbackMaterial_.reset();
#ifdef ATLANTIS_OPAQUE_PROBE
  probeResolvers_ = {};
  probeRecords_ = {};
  probeSampler_.reset();
#endif
  materialResourceMap_.clear();
  defaultEmissiveTexture_.reset();  // Plan 0046 Milestone 1: after the Materials borrowing it
  samplerResourceMap_.clear();
  sampledTextureResourceMap_.clear();
  cameraBuffer_.reset();
  audioHost_.shutdown();
  waterHost_.releaseGpuResources(device_.get());
  terrainBlendHost_.releaseGpuResources(device_.get());
  foliageFieldHost_.releaseGpuResources(device_.get());
  decalHost_.releaseGpuResources(device_.get());
  vfxHost_.releaseGpuResources(device_.get());
  uiRenderHost_.releaseGpuResources(device_.get());
  hudHost_.releaseGpuResources();
  lodHost_.clearGroups();
  lightHost_.clearAll();
  windHost_.clearAll();
  animationHost_.clear();
  meshResourceMap_.clear();
  // Plan 0028 Human-Approved Implementation Deviation: must release after
  // Mesh/Material resources and before Device, matching this member's own
  // declared reverse-destruction-order intent (runtime_application.h) --
  // shutdown()'s own explicit sequence previously omitted this line.
  environmentLightingResources_.reset();
  lastDiffuseGiLighting_.reset();
  headlessOffscreen_.reset();
  presentation_.reset();
  device_.reset();
  // platformSession_ is deliberately NOT touched here -- its own
  // destructor (guaranteed to run only after every member above) is the
  // ONLY place platform::shutdown() is ever called.

  lifecycle_.markShutDown();
  lastExitReason_ =
      hadFailure ? RuntimeExitReason::UnrecoverableRuntimeError : RuntimeExitReason::Success;
  return lastExitReason_;
}

std::uint32_t RuntimeApplication::animationClipCount(const atlantis::asset_system::EntityGuid& entityGuid) const noexcept {
  if (!scene_) return 0u;
  std::optional<world::ecs::EntityId> resolved;
  if (const auto it = entityLifecycle_.find(entityGuid); it != entityLifecycle_.end()) resolved = it->second.entityId;
  return animationHost_.clipCountForEntity(*scene_, entityGuid, resolved);
}

std::optional<RuntimeAnimationClipInfo> RuntimeApplication::animationClipInfo(
    const atlantis::asset_system::EntityGuid& entityGuid, std::uint32_t clipIndex) const {
  if (!scene_) return std::nullopt;
  std::optional<world::ecs::EntityId> resolved;
  if (const auto it = entityLifecycle_.find(entityGuid); it != entityLifecycle_.end()) resolved = it->second.entityId;
  return animationHost_.clipInfoForEntity(*scene_, entityGuid, clipIndex, resolved);
}

bool RuntimeApplication::playAnimation(const atlantis::asset_system::EntityGuid& entityGuid, std::string_view clipName,
                                       bool loop, float speed, float blendDurationSeconds) {
  if (!scene_ || !device_) return false;
  std::optional<world::ecs::EntityId> resolved;
  if (const auto it = entityLifecycle_.find(entityGuid); it != entityLifecycle_.end()) resolved = it->second.entityId;
  return animationHost_.playAnimation(*scene_, *device_, entityGuid, clipName, loop, speed, blendDurationSeconds,
                                      resolved);
}

bool RuntimeApplication::playAnimationBatch(std::span<const PlayAnimationBatchItem> items) {
  if (!scene_ || !device_) return false;
  if (items.empty()) return true;
  playAnimationBatchResolvedScratch_.clear();
  playAnimationBatchResolvedScratch_.reserve(items.size());
  for (const PlayAnimationBatchItem& item : items) {
    if (const auto it = entityLifecycle_.find(item.entity); it != entityLifecycle_.end()) {
      playAnimationBatchResolvedScratch_.push_back(it->second.entityId);
    } else {
      playAnimationBatchResolvedScratch_.push_back(std::nullopt);
    }
  }
  return animationHost_.playAnimationBatch(*scene_, *device_, items, playAnimationBatchResolvedScratch_);
}

bool RuntimeApplication::submitAnimationPoses(std::span<const AnimationPoseCommand> commands) {
  if (!scene_ || !device_) return false;
  if (commands.empty()) return true;
  playAnimationBatchResolvedScratch_.clear();
  playAnimationBatchResolvedScratch_.reserve(commands.size());
  for (const AnimationPoseCommand& cmd : commands) {
    if (const auto it = entityLifecycle_.find(cmd.entity); it != entityLifecycle_.end()) {
      playAnimationBatchResolvedScratch_.push_back(it->second.entityId);
    } else {
      playAnimationBatchResolvedScratch_.push_back(std::nullopt);
    }
  }
  return animationHost_.submitAnimationPoses(*scene_, *device_, commands, playAnimationBatchResolvedScratch_);
}

std::optional<AnimationJointInfo> RuntimeApplication::animationJointInfo(
    const atlantis::asset_system::EntityGuid& entityGuid, std::uint32_t jointIndex) const {
  if (!scene_) return std::nullopt;
  std::optional<world::ecs::EntityId> resolved;
  if (const auto it = entityLifecycle_.find(entityGuid); it != entityLifecycle_.end()) resolved = it->second.entityId;
  return animationHost_.jointInfoForEntity(*scene_, entityGuid, jointIndex, resolved);
}

bool RuntimeApplication::setAnimationBoneMask(std::uint32_t maskId, std::span<const float> jointWeights) {
  return animationHost_.setBoneMask(maskId, jointWeights);
}

bool RuntimeApplication::submitAnimationLayeredPoses(std::span<const AnimationLayeredPoseCommand> commands) {
  if (!scene_ || !device_) return false;
  if (commands.empty()) return true;
  playAnimationBatchResolvedScratch_.clear();
  playAnimationBatchResolvedScratch_.reserve(commands.size());
  for (const AnimationLayeredPoseCommand& cmd : commands) {
    if (const auto it = entityLifecycle_.find(cmd.entity); it != entityLifecycle_.end()) {
      playAnimationBatchResolvedScratch_.push_back(it->second.entityId);
    } else {
      playAnimationBatchResolvedScratch_.push_back(std::nullopt);
    }
  }
  return animationHost_.submitAnimationLayeredPoses(*scene_, *device_, commands, playAnimationBatchResolvedScratch_);
}

bool RuntimeApplication::setAnimationSocket(const AnimationSocketDesc& desc) {
  if (!scene_) return false;
  std::optional<world::ecs::EntityId> resolved;
  if (const auto it = entityLifecycle_.find(desc.entity); it != entityLifecycle_.end()) resolved = it->second.entityId;
  return animationHost_.setSocket(*scene_, desc, resolved);
}

bool RuntimeApplication::removeAnimationSocket(const atlantis::asset_system::EntityGuid& entityGuid,
                                               std::string_view socketName) noexcept {
  if (!scene_) return false;
  std::optional<world::ecs::EntityId> resolved;
  if (const auto it = entityLifecycle_.find(entityGuid); it != entityLifecycle_.end()) resolved = it->second.entityId;
  return animationHost_.removeSocket(*scene_, entityGuid, socketName, resolved);
}

std::optional<AnimationSocketPose> RuntimeApplication::animationSocketPose(
    const atlantis::asset_system::EntityGuid& entityGuid, std::string_view socketName) {
  if (!scene_) return std::nullopt;
  std::optional<world::ecs::EntityId> resolved;
  if (const auto it = entityLifecycle_.find(entityGuid); it != entityLifecycle_.end()) resolved = it->second.entityId;
  return animationHost_.evaluateSocketWorldPose(*scene_, entityGuid, socketName, resolved);
}

bool RuntimeApplication::attachEntityToAnimationSocket(const atlantis::asset_system::EntityGuid& hostEntityGuid,
                                                       std::string_view socketName,
                                                       const atlantis::asset_system::EntityGuid& attachedEntityGuid) {
  if (!scene_) return false;
  std::optional<world::ecs::EntityId> resolvedHost;
  std::optional<world::ecs::EntityId> resolvedAttached;
  if (const auto it = entityLifecycle_.find(hostEntityGuid); it != entityLifecycle_.end()) {
    resolvedHost = it->second.entityId;
  }
  if (const auto it = entityLifecycle_.find(attachedEntityGuid); it != entityLifecycle_.end()) {
    resolvedAttached = it->second.entityId;
  }
  return animationHost_.attachEntityToSocket(*scene_, hostEntityGuid, socketName, attachedEntityGuid, resolvedHost,
                                             resolvedAttached);
}

bool RuntimeApplication::stopAnimation(const atlantis::asset_system::EntityGuid& entityGuid) noexcept {
  if (!scene_) return false;
  std::optional<world::ecs::EntityId> resolved;
  if (const auto it = entityLifecycle_.find(entityGuid); it != entityLifecycle_.end()) resolved = it->second.entityId;
  return animationHost_.stopAnimation(*scene_, entityGuid, resolved);
}

void RuntimeApplication::stepAnimations(float deltaSeconds) {
  if (!scene_) return;
  animationHost_.stepAnimations(
      *scene_, deltaSeconds,
      [](world::ecs::EntityId id, const void* ctx) noexcept {
        return !static_cast<const RuntimeApplication*>(ctx)->isEntityInactive(id);
      },
      this);
}

std::optional<RuntimeAnimationState> RuntimeApplication::animationState(
    const atlantis::asset_system::EntityGuid& entityGuid) const noexcept {
  if (!scene_) return std::nullopt;
  std::optional<world::ecs::EntityId> resolved;
  if (const auto it = entityLifecycle_.find(entityGuid); it != entityLifecycle_.end()) resolved = it->second.entityId;
  return animationHost_.animationStateForEntity(*scene_, entityGuid, resolved);
}

AnimationHostStats RuntimeApplication::animationStats() const noexcept { return animationHost_.stats(); }

void RuntimeApplication::setHudCommands(std::vector<HudCommand> commands) { hudHost_.setCommands(std::move(commands)); }

std::optional<std::uint32_t> RuntimeApplication::registerUiTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                        std::span<const std::uint8_t> rgbaPixels,
                                                                        bool nearestFilter) {
  return uiRenderHost_.registerTextureRgba8(width, height, rgbaPixels, nearestFilter);
}

bool RuntimeApplication::releaseUiTexture(std::uint32_t handle) {
  return uiRenderHost_.releaseTexture(handle, device_.get());
}

bool RuntimeApplication::submitUiBatches(atlantis::rhi::Extent2D displayExtent,
                                         std::span<const atlantis::renderer::UiVertex> vertices,
                                         std::span<const std::uint32_t> indices,
                                         std::span<const UiSubmittedBatch> batches) {
  return uiRenderHost_.submitBatches(displayExtent, vertices, indices, batches);
}

SafeAreaInsets RuntimeApplication::safeAreaInsets() const noexcept { return uiRenderHost_.safeAreaInsets(); }

void RuntimeApplication::setSafeAreaInsetsOverride(std::optional<SafeAreaInsets> insets) noexcept {
  uiRenderHost_.setSafeAreaInsetsOverride(insets);
}

std::optional<std::uint32_t> RuntimeApplication::registerDecalTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                           std::span<const std::uint8_t> rgbaPixels,
                                                                           bool nearestFilter, bool linearColorSpace) {
  return decalHost_.registerTextureRgba8(width, height, rgbaPixels, nearestFilter, linearColorSpace);
}

bool RuntimeApplication::releaseDecalTexture(std::uint32_t handle) {
  return decalHost_.releaseTexture(handle, device_.get());
}

bool RuntimeApplication::setProjectedDecals(std::span<const ProjectedDecalCommand> decals) {
  return decalHost_.setDecals(decals);
}

void RuntimeApplication::clearProjectedDecals() noexcept { decalHost_.clearDecals(); }

std::size_t RuntimeApplication::projectedDecalCount() const noexcept { return decalHost_.decalCount(); }

bool RuntimeApplication::setPbrDecals(std::span<const DeferredPbrDecalCommand> decals) {
  return decalHost_.setPbrDecals(decals);
}

void RuntimeApplication::clearPbrDecals() noexcept { decalHost_.clearPbrDecals(); }

std::size_t RuntimeApplication::pbrDecalCount() const noexcept { return decalHost_.pbrDecalCount(); }

std::optional<std::uint32_t> RuntimeApplication::registerWaterTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                         std::span<const std::uint8_t> rgbaPixels,
                                                                         bool generateMips) {
  return waterHost_.registerTextureRgba8(width, height, rgbaPixels, generateMips);
}

bool RuntimeApplication::releaseWaterTexture(std::uint32_t handle) {
  return waterHost_.releaseTexture(handle, device_.get());
}

bool RuntimeApplication::setWaterSurfaces(std::span<const WaterSurfaceCommand> surfaces) {
  return waterHost_.setWaterSurfaces(surfaces);
}

void RuntimeApplication::clearWaterSurfaces() noexcept { waterHost_.clearWaterSurfaces(); }

std::size_t RuntimeApplication::waterSurfaceCount() const noexcept { return waterHost_.waterSurfaceCount(); }

bool RuntimeApplication::setTerrainBaseBlend(const TerrainBaseBlendConfig& config,
                                             std::span<const std::uint8_t> heightMaskRgba8,
                                             std::span<const std::uint8_t> albedoSrgbRgba8) {
  return terrainBlendHost_.setBaseBlend(config, heightMaskRgba8, albedoSrgbRgba8);
}

void RuntimeApplication::clearTerrainBaseBlend() noexcept { terrainBlendHost_.clearBaseBlend(); }

bool RuntimeApplication::hasTerrainBaseBlend() const noexcept { return terrainBlendHost_.hasBaseBlend(); }

bool RuntimeApplication::setFoliageField(const FoliageFieldConfig& config,
                                         std::span<const std::uint8_t> heightMaskRgba8,
                                         std::span<const std::uint8_t> densityRgba8,
                                         std::span<const std::uint8_t> groundAlbedoSrgbRgba8) {
  return foliageFieldHost_.setFoliageField(config, heightMaskRgba8, densityRgba8, groundAlbedoSrgbRgba8);
}

void RuntimeApplication::clearFoliageField() noexcept { foliageFieldHost_.clearFoliageField(); }

bool RuntimeApplication::hasFoliageField() const noexcept { return foliageFieldHost_.hasFoliageField(); }

Result<std::monostate, EntityLifecycleError> RuntimeApplication::registerMeshLodGroup(
    const MeshLodGroupRegistration& registration) {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (!LodHost::validateRegistration(registration)) {
    return R::Err(EntityLifecycleError::InvalidArgument);
  }
  if (lifecycle_.state() == RuntimeLifecycleState::Failed || !device_ || !renderPipeline_) {
    return R::Err(EntityLifecycleError::RuntimeError);
  }

  const asset_system::AssetId baseId = asset_system::assetKey(registration.baseMeshGuid);
  std::array<asset_system::AssetId, renderer::kMaxMeshLodLevels> levelIds{};
  for (std::uint32_t i = 0; i < registration.levelCount; ++i) {
    if (auto loaded = ensureCatalogMeshLoaded(registration.levelMeshGuids[i]); loaded.isErr()) {
      return R::Err(loaded.error());
    }
    levelIds[i] = asset_system::assetKey(registration.levelMeshGuids[i]);
    if (!meshResourceMap_.contains(levelIds[i])) {
      return R::Err(EntityLifecycleError::NotFound);
    }
  }

  // Detect whether LOD0 is skinned; if so, load & validate matching jointCount on all coarser LOD meshes.
  const bool baseSkinned =
      animationHost_.ensureMeshSkinLoaded(assetCatalogPath_, levelIds[0], meshResourceMap_.at(levelIds[0]), *device_);
  const std::uint32_t baseJointCount = baseSkinned ? animationHost_.jointCountForMesh(levelIds[0]) : 0U;

  renderer::MeshLodGroup resolved{};
  resolved.levelCount = registration.levelCount;
  resolved.hysteresis = registration.hysteresis;
  resolved.shadowLodBias = registration.shadowLodBias;
  resolved.cullScreenHeight = registration.cullScreenHeight;
  resolved.boundingRadiusOverride = registration.boundingRadiusOverride;

  std::vector<asset_system::AssetId> newPins;
  newPins.reserve(registration.levelCount);
  for (std::uint32_t i = 0; i < registration.levelCount; ++i) {
    const asset_system::AssetId lvlId = levelIds[i];
    const renderer::Mesh& lvlMesh = meshResourceMap_.at(lvlId);
    const rhi::Buffer* lvlSkin = nullptr;
    if (baseSkinned && baseJointCount > 0U) {
      if (i > 0U && !animationHost_.ensureMeshSkinLoaded(assetCatalogPath_, lvlId, lvlMesh, *device_)) {
        ATLANTIS_LOG_WARN("LodHost: skinned LOD{} mesh {} is missing a valid .askin buffer", i,
                          asset_system::toString(registration.levelMeshGuids[i]));
        return R::Err(EntityLifecycleError::InvalidArgument);
      }
      lvlSkin = animationHost_.skinBufferForMesh(lvlId);
      const std::uint32_t lvlJointCount = animationHost_.jointCountForMesh(lvlId);
      if (lvlSkin == nullptr || lvlJointCount != baseJointCount) {
        ATLANTIS_LOG_WARN("LodHost: skinned LOD{} mesh {} jointCount {} does not match base LOD0 jointCount {}", i,
                          asset_system::toString(registration.levelMeshGuids[i]), lvlJointCount, baseJointCount);
        return R::Err(EntityLifecycleError::InvalidArgument);
      }
    }
    resolved.levels[i] = renderer::MeshLodLevel{
        .mesh = &lvlMesh,
        .skinBuffer = lvlSkin,
        .minScreenHeight = registration.minScreenHeights[i],
    };
    newPins.push_back(lvlId);
  }

  for (const asset_system::AssetId id : newPins) {
    lodMeshPins_[id]++;
  }
  const auto previousPins = lodHost_.registerResolvedGroup(baseId, resolved, std::move(newPins));
  for (const asset_system::AssetId id : previousPins) {
    if (auto it = lodMeshPins_.find(id); it != lodMeshPins_.end()) {
      if (it->second <= 1U) {
        lodMeshPins_.erase(it);
      } else {
        --(it->second);
      }
    }
  }
  return R::Ok(std::monostate{});
}

bool RuntimeApplication::unregisterMeshLodGroup(const asset_system::AssetGuid& baseMeshGuid) {
  if (baseMeshGuid == asset_system::AssetGuid{}) return false;
  const asset_system::AssetId baseId = asset_system::assetKey(baseMeshGuid);
  std::vector<asset_system::AssetId> releasedPins;
  if (!lodHost_.unregisterGroup(baseId, releasedPins)) return false;
  for (const asset_system::AssetId id : releasedPins) {
    if (auto it = lodMeshPins_.find(id); it != lodMeshPins_.end()) {
      if (it->second <= 1U) {
        lodMeshPins_.erase(it);
      } else {
        --(it->second);
      }
    }
  }
  return true;
}

bool RuntimeApplication::setGlobalLodBias(float lodBias, std::int32_t forcedLod) noexcept {
  return lodHost_.setGlobalBias(lodBias, forcedLod);
}

RuntimeLodStats RuntimeApplication::lodStats() const noexcept { return lodHost_.stats(); }

std::optional<std::uint32_t> RuntimeApplication::registerVfxProgramAvfx(std::span<const std::byte> avfxBytes) {
  return vfxHost_.registerProgramAvfx(avfxBytes);
}

std::optional<std::uint32_t> RuntimeApplication::registerVfxProgramAsset(
    const atlantis::asset_system::AssetGuid& assetGuid) {
  if (assetCatalogPath_.empty()) return std::nullopt;
  const auto catalog = atlantis::asset_system::loadAssetCatalog(assetCatalogPath_);
  if (catalog.isErr()) return std::nullopt;
  const std::filesystem::path catalogDir = std::filesystem::path(assetCatalogPath_).parent_path();
  return vfxHost_.registerProgramFromCatalog(catalog.value(), catalogDir, assetGuid);
}

bool RuntimeApplication::reloadVfxProgramAvfx(std::uint32_t handle, std::span<const std::byte> avfxBytes) {
  return vfxHost_.reloadProgramAvfx(handle, avfxBytes);
}

bool RuntimeApplication::releaseVfxProgram(std::uint32_t handle) noexcept {
  return vfxHost_.releaseProgram(handle);
}

std::optional<std::uint32_t> RuntimeApplication::registerVfxTextureRgba8(std::uint32_t width, std::uint32_t height,
                                                                         std::span<const std::uint8_t> rgbaPixels,
                                                                         bool nearestFilter) {
  return vfxHost_.registerTextureRgba8(width, height, rgbaPixels, nearestFilter);
}

bool RuntimeApplication::releaseVfxTexture(std::uint32_t handle) {
  return vfxHost_.releaseTexture(handle, device_.get());
}

bool RuntimeApplication::attachVfxToEntity(std::uint64_t instanceHandle,
                                           const atlantis::asset_system::EntityGuid& entityGuid,
                                           std::array<float, 3> localOffset, float scale, bool followRotation,
                                           bool autoDrainOnDestroy) {
  if (!scene_ || !vfxHost_.evaluator().isHandleAlive(instanceHandle)) return false;
  for (float v : localOffset) {
    if (!std::isfinite(v)) return false;
  }
  if (!std::isfinite(scale) || scale <= 0.0f) return false;
  std::optional<atlantis::world::ecs::EntityId> entity;
  if (const auto it = entityLifecycle_.find(entityGuid); it != entityLifecycle_.end()) {
    entity = it->second.entityId;
  } else {
    entity = scene_->entities.find(entityGuid);
  }
  if (!entity.has_value() || !scene_->world.isValid(*entity) || isEntityInactive(*entity)) return false;
  if (scene_->world.get<atlantis::world::WorldMatrix>(*entity).isErr()) return false;

  for (auto& existing : vfxEntityAttachments_) {
    if (existing.instanceHandle == instanceHandle) {
      existing.entityGuid = entityGuid;
      existing.localOffset = localOffset;
      existing.scale = scale;
      existing.followRotation = followRotation;
      existing.autoDrainOnDestroy = autoDrainOnDestroy;
      syncAttachedVfxInstances();
      return true;
    }
  }
  vfxEntityAttachments_.push_back(VfxEntityAttachment{
      .instanceHandle = instanceHandle,
      .entityGuid = entityGuid,
      .localOffset = localOffset,
      .scale = scale,
      .followRotation = followRotation,
      .autoDrainOnDestroy = autoDrainOnDestroy,
  });
  syncAttachedVfxInstances();
  return true;
}

bool RuntimeApplication::detachVfxFromEntity(std::uint64_t instanceHandle) noexcept {
  const auto it = std::ranges::find_if(
      vfxEntityAttachments_, [instanceHandle](const auto& a) { return a.instanceHandle == instanceHandle; });
  if (it == vfxEntityAttachments_.end()) return false;
  vfxEntityAttachments_.erase(it);
  return true;
}

void RuntimeApplication::clearVfxEntityAttachments() noexcept {
  vfxEntityAttachments_.clear();
}

void RuntimeApplication::syncAttachedVfxInstances() {
  if (vfxEntityAttachments_.empty()) return;
  if (!scene_) {
    for (const auto& a : vfxEntityAttachments_) {
      if (a.autoDrainOnDestroy) static_cast<void>(vfxHost_.stop(a.instanceHandle, VfxStopMode::Drain));
    }
    vfxEntityAttachments_.clear();
    return;
  }
  std::size_t write = 0U;
  for (std::size_t i = 0U; i < vfxEntityAttachments_.size(); ++i) {
    const auto& a = vfxEntityAttachments_[i];
    if (!vfxHost_.evaluator().isHandleAlive(a.instanceHandle)) continue;
    std::optional<atlantis::world::ecs::EntityId> entity;
    if (const auto it = entityLifecycle_.find(a.entityGuid); it != entityLifecycle_.end()) {
      entity = it->second.entityId;
    } else {
      entity = scene_->entities.find(a.entityGuid);
    }
    if (!entity.has_value() || !scene_->world.isValid(*entity) || isEntityInactive(*entity)) {
      if (a.autoDrainOnDestroy) {
        static_cast<void>(vfxHost_.stop(a.instanceHandle, VfxStopMode::Drain));
      }
      continue;
    }
    const auto wm = scene_->world.get<atlantis::world::WorldMatrix>(*entity);
    if (wm.isErr()) {
      if (a.autoDrainOnDestroy) {
        static_cast<void>(vfxHost_.stop(a.instanceHandle, VfxStopMode::Drain));
      }
      continue;
    }
    const auto m = atlantis::world::toColumnMajor(wm.value());
    const float ox = a.localOffset[0];
    const float oy = a.localOffset[1];
    const float oz = a.localOffset[2];
    VfxTransform tr{};
    tr.scale = a.scale;
    if (a.followRotation) {
      tr.position = {
          m[0] * ox + m[4] * oy + m[8] * oz + m[12],
          m[1] * ox + m[5] * oy + m[9] * oz + m[13],
          m[2] * ox + m[6] * oy + m[10] * oz + m[14],
      };
      const float nyLen = std::sqrt(m[4] * m[4] + m[5] * m[5] + m[6] * m[6]);
      if (std::isfinite(nyLen) && nyLen > 1e-6f) {
        tr.normal = {m[4] / nyLen, m[5] / nyLen, m[6] / nyLen};
      } else {
        tr.normal = {0.0f, 1.0f, 0.0f};
      }
    } else {
      tr.position = {m[12] + ox, m[13] + oy, m[14] + oz};
      tr.normal = {0.0f, 1.0f, 0.0f};
    }
    static_cast<void>(vfxHost_.setTransform(a.instanceHandle, tr));
    if (write != i) vfxEntityAttachments_[write] = a;
    ++write;
  }
  vfxEntityAttachments_.resize(write);
}

bool RuntimeApplication::setDynamicLights(std::span<const DynamicLightCommand> lights) {
  return lightHost_.setDynamicLights(lights);
}

void RuntimeApplication::clearDynamicLights() noexcept { lightHost_.clearDynamicLights(); }

std::size_t RuntimeApplication::dynamicLightCount() const noexcept { return lightHost_.dynamicLightCount(); }

bool RuntimeApplication::setAreaLights(std::span<const AreaLightCommand> lights) {
  return lightHost_.setAreaLights(lights);
}

void RuntimeApplication::clearAreaLights() noexcept { lightHost_.clearAreaLights(); }

std::size_t RuntimeApplication::areaLightCount() const noexcept { return lightHost_.areaLightCount(); }

void RuntimeApplication::populateAreaLightGpuScratch() noexcept {
  areaLightGpuScratch_.clear();
  for (const auto& al : mergedAreaLightsScratch_) {
    // Spec 0363 / ADR 0396 D1: pack both Direct Area Lights and Pure GI Emissive Cards (direct passes gate on AffectDirect).
    if ((al.flags & (kAreaLightFlagAffectDirect | kAreaLightFlagAffectGi)) == 0u || al.intensity <= 0.0f) continue;
    if (areaLightGpuScratch_.size() >= renderer::kMaxAreaLights) break;
    areaLightGpuScratch_.push_back(renderer::AreaLightGpu{
        .centerAndHalfW = {al.position[0], al.position[1], al.position[2], al.halfWidth},
        .rightAndHalfH = {al.right[0], al.right[1], al.right[2], al.halfHeight},
        .upAndRange = {al.up[0], al.up[1], al.up[2], al.range},
        .colorAndFlags = {al.color[0] * al.intensity, al.color[1] * al.intensity, al.color[2] * al.intensity,
                          std::bit_cast<float>(al.flags)},
    });
  }
}

bool RuntimeApplication::setAtmosphereOverride(const std::optional<AtmosphereOverrideCommand>& overrideCmd) noexcept {
  return lightHost_.setAtmosphereOverride(overrideCmd);
}

void RuntimeApplication::clearAtmosphereOverride() noexcept { lightHost_.clearAtmosphereOverride(); }

bool RuntimeApplication::hasAtmosphereOverride() const noexcept { return lightHost_.hasAtmosphereOverride(); }

bool RuntimeApplication::setContactShadows(const ContactShadowSettings& settings) noexcept {
  return lightHost_.setContactShadows(settings);
}

void RuntimeApplication::clearContactShadows() noexcept { lightHost_.clearContactShadows(); }

const ContactShadowSettings& RuntimeApplication::contactShadows() const noexcept {
  return lightHost_.contactShadows();
}

bool RuntimeApplication::setColorGrading(const ColorGradingSettings& settings) noexcept {
  return lightHost_.setColorGrading(settings);
}

void RuntimeApplication::clearColorGrading() noexcept { lightHost_.clearColorGrading(); }

const ColorGradingSettings& RuntimeApplication::colorGrading() const noexcept {
  return lightHost_.colorGrading();
}

bool RuntimeApplication::setVolumetricFog(const VolumetricFogSettings& settings) noexcept {
  return lightHost_.setVolumetricFog(settings);
}

void RuntimeApplication::clearVolumetricFog() noexcept { lightHost_.clearVolumetricFog(); }

const VolumetricFogSettings& RuntimeApplication::volumetricFog() const noexcept {
  return lightHost_.volumetricFog();
}

bool RuntimeApplication::setSkyAtmosphere(const SkyAtmosphereSettings& settings) noexcept {
  return lightHost_.setSkyAtmosphere(settings);
}

void RuntimeApplication::clearSkyAtmosphere() noexcept { lightHost_.clearSkyAtmosphere(); }

const SkyAtmosphereSettings& RuntimeApplication::skyAtmosphere() const noexcept {
  return lightHost_.skyAtmosphere();
}

bool RuntimeApplication::setSurfaceRealism(const SurfaceRealismSettings& settings) noexcept {
  return lightHost_.setSurfaceRealism(settings);
}

void RuntimeApplication::clearSurfaceRealism() noexcept { lightHost_.clearSurfaceRealism(); }

const SurfaceRealismSettings& RuntimeApplication::surfaceRealism() const noexcept {
  return lightHost_.surfaceRealism();
}

bool RuntimeApplication::ensureDiffuseGiSurfaceCacheReady() {
  if (diffuseGiSurfaceCache_.has_value() && diffuseGiSurfaceCache_->refusal.empty() &&
      !diffuseGiSurfaceCache_->bomWords.empty()) {
    return true;
  }
  if (!scene_ || !renderPipeline_) return false;

  const StaticVoxelMeshMap* geomSource = nullptr;
  StaticVoxelMeshMap tempGeom;
  if (pickGeometryRetained_ && !pickGeometry_.empty()) {
    geomSource = &pickGeometry_;
  } else {
    const asset_system::AssetCatalog* catalog = sceneEnvironmentCatalog_.get();
    std::optional<asset_system::AssetCatalog> loadedCatalog;
    if (catalog == nullptr && !assetCatalogPath_.empty()) {
      auto res = asset_system::loadAssetCatalog(assetCatalogPath_);
      if (res.isOk()) {
        loadedCatalog.emplace(std::move(res.value()));
        catalog = &*loadedCatalog;
      }
    }
    if (catalog == nullptr) return false;
    const auto& layout = renderPipeline_->shaders().minimalMesh.layout;
    for (const auto& [meshId, _] : meshResourceMap_) {
      const auto* rec = catalog->find(meshId);
      if (rec == nullptr || rec->type != asset_system::CatalogAssetType::Mesh) continue;
      auto loaded = asset_system::loadStaticMeshAsset(rec->artifact, rec->metadata);
      if (loaded.isErr()) continue;
      const auto& md = loaded.value();
      auto pick = md.indexType() == asset_system::MeshIndexType::Uint32
                      ? detail::buildPickGeometry(layout, md.vertexBytes(), md.indices32())
                      : detail::buildPickGeometry(layout, md.vertexBytes(), md.indices());
      pick.assetGuid = rec->guid;
      tempGeom.emplace(meshId, std::move(pick));
    }
    if (tempGeom.empty()) return false;
    geomSource = &tempGeom;
  }

#if defined(__ANDROID__)
  constexpr bool kAndroidMobileGi = true;
#else
  constexpr bool kAndroidMobileGi = false;
#endif
  const bool mobileGiPreset = kAndroidMobileGi || renderPathRequest_ == RenderPath::Forward;
  StaticVoxelSceneCache scrollCache{};
  auto built = detail::buildSceneSurfaceCacheUpload(*scene_, *geomSource, materialDataMap_, textureDataMap_,
                                                    sceneGeneration_ + 1U, std::nullopt, &scrollCache,
                                                    ++diffuseGiUploadRevision_, mobileGiPreset);
  if (!built.refusal.empty() || built.bomWords.empty()) return false;
  scrollCache.meshes =
      pickGeometryRetained_ ? std::make_shared<StaticVoxelMeshMap>(*geomSource)
                            : std::make_shared<StaticVoxelMeshMap>(std::move(tempGeom));
  diffuseGiSurfaceCache_.emplace(std::move(built));
  diffuseGiVoxelCache_ = std::make_shared<const StaticVoxelSceneCache>(std::move(scrollCache));
  if (diffuseGiScroller_) {
    diffuseGiScroller_->invalidate(sceneGeneration_ + 1U);
    diffuseGiScroller_->seedNearState(*diffuseGiSurfaceCache_);
  }
  hasDiffuseGiRequestedCenter_ = false;
  hasDiffuseGiFarRequestedCenter_ = false;
  hasDiffuseGiFarFieldRequestedCenter_ = false;
  diffuseGiFarUploadRevision_ = 1U;
  diffuseGiFarFieldUploadRevision_ = 1U;
  return true;
}

bool RuntimeApplication::setGiQualityTier(GiQualityTier tier) {
  const auto profile = renderer::giQualityProfile(tier);
  // Spec 0345 / ADR 0379 D1: Off & Low (Near-only ProbeWorld) run on Forward & Android; Medium/High require Deferred.
  const bool requiresDeferred = (tier == GiQualityTier::Medium || tier == GiQualityTier::High);
#if defined(__ANDROID__) || !defined(ATLANTIS_DEFERRED_FRAME)
  if (requiresDeferred) return false;
#else
  if (requiresDeferred && renderPathRequest_ != RenderPath::Deferred) return false;
#endif
  if (giQualityTier_.has_value() && *giQualityTier_ == tier && diffuseGiMode_ == profile.diffuseMode &&
      specularGiMode_ == profile.specularMode) {
    return true;
  }
  if (tier != GiQualityTier::Off && !ensureDiffuseGiSurfaceCacheReady()) {
    return false;
  }
  if (device_) {
    // Drain in-flight frames before DeferredKey retires and reallocates GI GPU buffers on next runFrame().
    (void)device_->waitIdle();
  }
  giQualityTier_ = tier;
  diffuseGiMode_ = profile.diffuseMode;
  specularGiMode_ = profile.specularMode;
  lastDiffuseGiLighting_.reset();
  return true;
}

void RuntimeApplication::setGiDebugView(GiDebugView view) noexcept {
  giDebugView_ = (static_cast<std::uint32_t>(view) < renderer::kGiDebugViewCount) ? view : GiDebugView::Off;
}

LiveViewGiStats RuntimeApplication::giStats() const noexcept {
  LiveViewGiStats s = lastGiStats_;
  s.qualityTier = giQualityTier_.value_or(GiQualityTier::High);
  s.diffuseMode = diffuseGiMode_;
  s.specularMode = specularGiMode_;
  s.debugView = giDebugView_;
  if (!s.deferredActive && renderPathRequest_ == RenderPath::Deferred && s.activeFlags == 0U) {
    s.deferredActive = true;
  }
  return s;
}

Result<std::monostate, EntityLifecycleError> RuntimeApplication::setEntityEmissive(
    const asset_system::EntityGuid& guid, std::optional<std::array<float, 3>> linearRgb) {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (guid == asset_system::EntityGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
  if (linearRgb.has_value()) {
    for (float c : *linearRgb) {
      if (!std::isfinite(c) || c < 0.0f || c > 1000.0f) return R::Err(EntityLifecycleError::InvalidArgument);
    }
  }
  if (!scene_) return R::Err(EntityLifecycleError::RuntimeError);
  if (worldAccess_ && worldAccess_->hasPending()) applyPendingWorldCommands();
  const auto it = entityLifecycle_.find(guid);
  if (it == entityLifecycle_.end()) return R::Err(EntityLifecycleError::NotFound);
  if (linearRgb.has_value()) {
    entityEmissiveOverrides_[it->second.entityId] = *linearRgb;
  } else {
    entityEmissiveOverrides_.erase(it->second.entityId);
  }
  return R::Ok(std::monostate{});
}

Result<std::optional<std::array<float, 3>>, EntityLifecycleError> RuntimeApplication::entityEmissive(
    const asset_system::EntityGuid& guid) const {
  using R = Result<std::optional<std::array<float, 3>>, EntityLifecycleError>;
  if (guid == asset_system::EntityGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
  if (!scene_) return R::Err(EntityLifecycleError::RuntimeError);
  const auto it = entityLifecycle_.find(guid);
  if (it == entityLifecycle_.end()) return R::Err(EntityLifecycleError::NotFound);
  if (const auto oit = entityEmissiveOverrides_.find(it->second.entityId); oit != entityEmissiveOverrides_.end()) {
    return R::Ok(std::optional<std::array<float, 3>>{oit->second});
  }
  return R::Ok(std::optional<std::array<float, 3>>{std::nullopt});
}

bool RuntimeApplication::setGlobalWind(const GlobalWindState& state) noexcept {
  return windHost_.setGlobalWind(state);
}

GlobalWindState RuntimeApplication::globalWind() const noexcept { return windHost_.globalWind(); }

bool RuntimeApplication::registerMeshWindProfile(const MeshWindProfile& profile) {
  return windHost_.registerMeshProfile(profile);
}

bool RuntimeApplication::unregisterMeshWindProfile(const asset_system::AssetGuid& baseMeshGuid) noexcept {
  return windHost_.unregisterMeshProfile(baseMeshGuid);
}

std::size_t RuntimeApplication::meshWindProfileCount() const noexcept { return windHost_.profileCount(); }

std::optional<std::uint32_t> RuntimeApplication::loadAudioWav(const std::string& utf8Path) {
  return audioHost_.loadWavFile(utf8Path);
}

bool RuntimeApplication::unloadAudioClip(std::uint32_t clipId) { return audioHost_.unloadClip(clipId); }

bool RuntimeApplication::playAudioSfx(std::uint32_t clipId, float volume, float pitch, float pan) {
  return audioHost_.playSfx(clipId, volume, pitch, pan);
}

bool RuntimeApplication::playAudioBgm(std::uint32_t clipId, bool loop, float volume) {
  return audioHost_.playBgm(clipId, loop, volume);
}

void RuntimeApplication::stopAudioBgm() { audioHost_.stopBgm(); }
void RuntimeApplication::setAudioPaused(bool paused) { audioHost_.setPaused(paused); }

bool RuntimeApplication::setAudioBusVolume(AudioBus bus, float volume) { return audioHost_.setBusVolume(bus, volume); }

RuntimeAudioStatus RuntimeApplication::audioStatus() const noexcept { return audioHost_.status(); }

const char* toString(EntityLifecycleError error) noexcept {
  switch (error) {
    case EntityLifecycleError::InvalidArgument: return "InvalidArgument";
    case EntityLifecycleError::NotFound: return "NotFound";
    case EntityLifecycleError::Refused: return "Refused";
    case EntityLifecycleError::RuntimeError: return "RuntimeError";
  }
  return "Unknown";
}

namespace {

[[nodiscard]] std::array<float, 16> composeLifecycleTrsColumnMajor(const atlantis::world::Transform& t) noexcept {
  const float cx = std::cos(t.localEulerAnglesRadians.x), sx = std::sin(t.localEulerAnglesRadians.x);
  const float cy = std::cos(t.localEulerAnglesRadians.y), sy = std::sin(t.localEulerAnglesRadians.y);
  const float cz = std::cos(t.localEulerAnglesRadians.z), sz = std::sin(t.localEulerAnglesRadians.z);
  const float r00 = cy * cz + sy * sx * sz;
  const float r01 = -cy * sz + sy * sx * cz;
  const float r02 = sy * cx;
  const float r10 = cx * sz;
  const float r11 = cx * cz;
  const float r12 = -sx;
  const float r20 = -sy * cz + cy * sx * sz;
  const float r21 = sy * sz + cy * sx * cz;
  const float r22 = cy * cx;
  return {
      r00 * t.localScale.x, r10 * t.localScale.x, r20 * t.localScale.x, 0.0f,
      r01 * t.localScale.y, r11 * t.localScale.y, r21 * t.localScale.y, 0.0f,
      r02 * t.localScale.z, r12 * t.localScale.z, r22 * t.localScale.z, 0.0f,
      t.localPosition.x, t.localPosition.y, t.localPosition.z, 1.0f,
  };
}

[[nodiscard]] bool isFiniteTransform(const atlantis::world::Transform& t) noexcept {
  return std::isfinite(t.localPosition.x) && std::isfinite(t.localPosition.y) && std::isfinite(t.localPosition.z) &&
         std::isfinite(t.localEulerAnglesRadians.x) && std::isfinite(t.localEulerAnglesRadians.y) &&
         std::isfinite(t.localEulerAnglesRadians.z) && std::isfinite(t.localScale.x) &&
         std::isfinite(t.localScale.y) && std::isfinite(t.localScale.z);
}

}  // namespace

void RuntimeApplication::seedEntityLifecycleState() {
  entityLifecycle_.clear();
  inactiveEntities_.clear();
  entityEmissiveOverrides_.clear();
  if (!scene_) return;
  const auto rawEntries = scene_->entities.entries();
  std::vector<std::pair<atlantis::asset_system::EntityGuid, atlantis::world::ecs::EntityId>> entries(
      rawEntries.begin(), rawEntries.end());
  std::stable_sort(entries.begin(), entries.end(),
                   [](const auto& lhs, const auto& rhs) { return lhs.second.index() < rhs.second.index(); });
  for (const auto& [guid, id] : entries) {
    if (!scene_->world.isValid(id)) continue;
    entityLifecycle_.emplace(guid, EntityLifecycleRecord{id, nextEntityGeneration_++});
  }
}

bool RuntimeApplication::isEntityInactive(atlantis::world::ecs::EntityId entity) const noexcept {
  return !inactiveEntities_.empty() && inactiveEntities_.contains(entity);
}

bool RuntimeApplication::isEntityGuidInactive(const atlantis::asset_system::EntityGuid& guid) const noexcept {
  if (inactiveEntities_.empty()) return false;
  const auto it = entityLifecycle_.find(guid);
  return it != entityLifecycle_.end() && inactiveEntities_.contains(it->second.entityId);
}

std::optional<std::uint64_t> RuntimeApplication::entityGeneration(
    const atlantis::asset_system::EntityGuid& guid) const noexcept {
  if (!worldAccess_ || !scene_ || !worldAccess_->findEntity(guid)) return std::nullopt;
  const auto it = entityLifecycle_.find(guid);
  return it != entityLifecycle_.end() ? std::optional{it->second.generation} : std::nullopt;
}

std::optional<bool> RuntimeApplication::isEntityActive(
    const atlantis::asset_system::EntityGuid& guid) const noexcept {
  if (!worldAccess_ || !scene_ || !worldAccess_->findEntity(guid)) return std::nullopt;
  const auto it = entityLifecycle_.find(guid);
  if (it == entityLifecycle_.end()) return true;
  return !inactiveEntities_.contains(it->second.entityId);
}

std::optional<atlantis::asset_system::EntityGuid> RuntimeApplication::entityParent(
    const atlantis::asset_system::EntityGuid& guid) const noexcept {
  if (!worldAccess_ || !scene_ || !worldAccess_->findEntity(guid)) return std::nullopt;
  const auto it = entityLifecycle_.find(guid);
  if (it == entityLifecycle_.end() || it->second.parentGuid == atlantis::asset_system::EntityGuid{}) {
    return std::nullopt;
  }
  if (!worldAccess_->findEntity(it->second.parentGuid)) return std::nullopt;
  return it->second.parentGuid;
}

Result<std::monostate, EntityLifecycleError> RuntimeApplication::setEntityActive(
    const atlantis::asset_system::EntityGuid& guid, bool active, std::uint64_t expectedGeneration) {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (guid == asset_system::EntityGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
  if (!worldAccess_ || !scene_ || !worldAccess_->findEntity(guid)) return R::Err(EntityLifecycleError::NotFound);
  const auto it = entityLifecycle_.find(guid);
  if (it == entityLifecycle_.end()) return R::Err(EntityLifecycleError::NotFound);
  if (expectedGeneration != 0 && it->second.generation != expectedGeneration) {
    return R::Err(EntityLifecycleError::Refused);
  }
  if (active) {
    inactiveEntities_.erase(it->second.entityId);
  } else {
    inactiveEntities_.insert(it->second.entityId);
  }
  return R::Ok(std::monostate{});
}

Result<std::monostate, EntityLifecycleError> RuntimeApplication::ensureCatalogMeshLoaded(
    const asset_system::AssetGuid& meshGuid) {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (meshGuid == asset_system::AssetGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
  const asset_system::AssetId meshId = asset_system::assetKey(meshGuid);
  if (meshResourceMap_.contains(meshId)) return R::Ok(std::monostate{});
  if (assetCatalogPath_.empty() || !device_ || !renderPipeline_) return R::Err(EntityLifecycleError::RuntimeError);
  const auto catalog = asset_system::loadAssetCatalog(assetCatalogPath_);
  if (catalog.isErr()) return R::Err(EntityLifecycleError::RuntimeError);
  const auto* record = catalog.value().find(meshGuid);
  if (record == nullptr || record->type != asset_system::CatalogAssetType::Mesh) {
    return R::Err(EntityLifecycleError::NotFound);
  }
  auto loaded = asset_system::loadStaticMeshAsset(record->artifact, record->metadata);
  if (loaded.isErr()) return R::Err(EntityLifecycleError::RuntimeError);
  const auto& meshData = loaded.value();
  const auto& layout = renderPipeline_->shaders().minimalMesh.layout;
  auto created = meshData.indexType() == asset_system::MeshIndexType::Uint32
                     ? renderer::createMesh(*device_, layout, meshData.vertexBytes().data(),
                                            meshData.vertexBytes().size(), meshData.indices32().data(),
                                            static_cast<std::uint32_t>(meshData.indices32().size()),
                                            ATL_DEBUG_NAME("mesh:" + asset_system::toHexString(meshId)))
                     : renderer::createMesh(*device_, layout, meshData.vertexBytes().data(),
                                            meshData.vertexBytes().size(), meshData.indices().data(),
                                            static_cast<std::uint32_t>(meshData.indices().size()),
                                            ATL_DEBUG_NAME("mesh:" + asset_system::toHexString(meshId)));
  if (created.isErr()) return R::Err(EntityLifecycleError::RuntimeError);
  meshResourceMap_.emplace(meshId, std::move(created.value()));
  if (pickGeometryRetained_ || diffuseGiMode_ != DiffuseGiMode::Legacy) {
    auto pick = meshData.indexType() == asset_system::MeshIndexType::Uint32
                    ? detail::buildPickGeometry(layout, meshData.vertexBytes(), meshData.indices32())
                    : detail::buildPickGeometry(layout, meshData.vertexBytes(), meshData.indices());
    pick.assetGuid = record->guid;
    if (pickGeometryRetained_) {
      pickGeometry_.emplace(meshId, std::move(pick));
    } else {
      diffuseGiExtraMeshes_.emplace(meshId, std::move(pick));
    }
  }
  return R::Ok(std::monostate{});
}

Result<std::monostate, EntityLifecycleError> RuntimeApplication::ensureCatalogMaterialLoaded(
    const asset_system::AssetGuid& materialGuid) {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (materialGuid == asset_system::AssetGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
  const asset_system::AssetId matId = asset_system::assetKey(materialGuid);
  if (materialDataMap_.contains(matId)) return R::Ok(std::monostate{});
  if (assetCatalogPath_.empty()) return R::Err(EntityLifecycleError::RuntimeError);
  const auto catalog = asset_system::loadAssetCatalog(assetCatalogPath_);
  if (catalog.isErr()) return R::Err(EntityLifecycleError::RuntimeError);
  const auto* record = catalog.value().find(materialGuid);
  if (record == nullptr || record->type != asset_system::CatalogAssetType::Material) {
    return R::Err(EntityLifecycleError::NotFound);
  }
  auto loadedMat = asset_system::loadMaterialAsset(record->artifact, record->metadata, record);
  if (loadedMat.isErr()) return R::Err(EntityLifecycleError::RuntimeError);
  const auto& matData = loadedMat.value();

  std::unordered_map<asset_system::AssetId, asset_system::TextureAssetData> stagedTextures;
  const auto stageTexture = [&](asset_system::AssetId texId, bool usePreviewLoader)
      -> std::optional<EntityLifecycleError> {
    if (texId == 0 || sampledTextureResourceMap_.contains(texId) || textureDataMap_.contains(texId) ||
        stagedTextures.contains(texId)) {
      return std::nullopt;
    }
    const auto* texRec = catalog.value().find(texId);
    if (texRec == nullptr || texRec->type != asset_system::CatalogAssetType::Texture) {
      return EntityLifecycleError::NotFound;
    }
    if (usePreviewLoader) {
      auto texData = asset_system::loadPreviewBaseColorTexture(*texRec);
      if (texData.isErr()) return EntityLifecycleError::RuntimeError;
      stagedTextures.emplace(texId, std::move(texData.value()));
    } else {
      auto texData = asset_system::loadTextureAsset(texRec->artifact, texRec->metadata);
      if (texData.isErr()) return EntityLifecycleError::RuntimeError;
      stagedTextures.emplace(texId, std::move(texData.value()));
    }
    return std::nullopt;
  };
  const std::array<std::pair<asset_system::AssetId, bool>, 5> slots{{
      {matData.textureAsset, false},
      {matData.normalMapTexture, false},
      {matData.emissiveTexture, false},
      {matData.metallicRoughnessMap, true},
      {matData.occlusionMap, true},
  }};
  for (const auto& [texId, preview] : slots) {
    if (const auto err = stageTexture(texId, preview); err.has_value()) return R::Err(*err);
  }
  for (auto& [id, tex] : stagedTextures) textureDataMap_.emplace(id, std::move(tex));
  materialDataMap_.emplace(matId, matData);
  return R::Ok(std::monostate{});
}

Result<std::uint64_t, EntityLifecycleError> RuntimeApplication::spawnEntity(
    const asset_system::EntityGuid& guid, const world::Transform& transform,
    std::optional<asset_system::AssetGuid> meshGuid, std::optional<asset_system::AssetGuid> materialGuid,
    bool active) {
  using R = Result<std::uint64_t, EntityLifecycleError>;
  if (guid == asset_system::EntityGuid{} || !isFiniteTransform(transform)) {
    return R::Err(EntityLifecycleError::InvalidArgument);
  }
  if (!meshGuid.has_value() && materialGuid.has_value()) {
    return R::Err(EntityLifecycleError::InvalidArgument);
  }
  if (!worldAccess_ || !scene_ || !device_ || !renderPipeline_) return R::Err(EntityLifecycleError::RuntimeError);
  if (worldAccess_->hasPending()) applyPendingWorldCommands();
  if (worldAccess_->findEntity(guid)) return R::Err(EntityLifecycleError::Refused);

  if (meshGuid.has_value()) {
    if (auto res = ensureCatalogMeshLoaded(*meshGuid); res.isErr()) return R::Err(res.error());
  }
  if (materialGuid.has_value()) {
    if (auto res = ensureCatalogMaterialLoaded(*materialGuid); res.isErr()) return R::Err(res.error());
  }

  // O(1) owner spawn via ecs::createEntities + RuntimeWorldAccess index registration (Spec 0227 R2).
  auto created = world::ecs::createEntities(scene_->world, std::span<const asset_system::EntityGuid>{&guid, 1});
  if (created.isErr() || created.value().entries().size() != 1u) {
    return R::Err(EntityLifecycleError::RuntimeError);
  }
  const world::ecs::EntityId spawnedId = created.value().entries()[0].second;
  const world::WorldMatrix worldMat = world::toWorldMatrix(composeLifecycleTrsColumnMajor(transform));
  if (scene_->world.add<world::Transform>(spawnedId, transform).isErr() ||
      scene_->world.add<world::WorldMatrix>(spawnedId, worldMat).isErr()) {
    (void)scene_->world.destroyEntity(spawnedId);
    return R::Err(EntityLifecycleError::RuntimeError);
  }
  if (meshGuid.has_value()) {
    world::Renderable rend{};
    rend.meshAsset = asset_system::assetKey(*meshGuid);
    if (materialGuid.has_value()) rend.materialAsset = asset_system::assetKey(*materialGuid);
    if (scene_->world.add<world::Renderable>(spawnedId, rend).isErr()) {
      (void)scene_->world.destroyEntity(spawnedId);
      return R::Err(EntityLifecycleError::RuntimeError);
    }
  }

  worldAccess_->registerOwnerEntities(world::OwnerEntityBindings{&created.value()});
  const std::uint64_t generation = nextEntityGeneration_++;
  entityLifecycle_[guid] = EntityLifecycleRecord{spawnedId, generation};
  if (!active) inactiveEntities_.insert(spawnedId);
  return R::Ok(generation);
}

Result<std::monostate, EntityLifecycleError> RuntimeApplication::destroyEntity(
    const asset_system::EntityGuid& guid, std::uint64_t expectedGeneration) {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (guid == asset_system::EntityGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
  if (!worldAccess_ || !scene_) return R::Err(EntityLifecycleError::RuntimeError);
  if (worldAccess_->hasPending()) applyPendingWorldCommands();
  if (!worldAccess_->findEntity(guid)) return R::Err(EntityLifecycleError::NotFound);

  const auto it = entityLifecycle_.find(guid);
  if (it == entityLifecycle_.end()) return R::Err(EntityLifecycleError::NotFound);
  if (expectedGeneration != 0 && it->second.generation != expectedGeneration) {
    return R::Err(EntityLifecycleError::Refused);
  }
  if (scene_->activeCamera.has_value() && *scene_->activeCamera == it->second.entityId) {
    return R::Err(EntityLifecycleError::Refused);
  }

  const world::ecs::EntityId entityId = it->second.entityId;
  lodHost_.removeEntity(entityId);
  animationHost_.removeEntity(entityId);
  inactiveEntities_.erase(entityId);
  entityEmissiveOverrides_.erase(entityId);
  entityLifecycle_.erase(it);
  (void)scene_->world.destroyEntity(entityId);
  worldAccess_->unregisterOwnerEntities(std::span<const asset_system::EntityGuid>{&guid, 1});
  return R::Ok(std::monostate{});
}

namespace {

[[nodiscard]] EntityLifecycleError mapAccessError(world::access::AccessError err) noexcept {
  switch (err) {
    case world::access::AccessError::NilGuid:
    case world::access::AccessError::NonFiniteValue:
      return EntityLifecycleError::InvalidArgument;
    case world::access::AccessError::UnknownEntity:
    case world::access::AccessError::ComponentMissing:
      return EntityLifecycleError::NotFound;
    default:
      return EntityLifecycleError::Refused;
  }
}

}  // namespace

Result<std::monostate, EntityLifecycleError> RuntimeApplication::getEntityTransformsBatch(
    std::span<const asset_system::EntityGuid> guids,
    std::span<world::access::BulkTransformValue> outTransforms) const {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (guids.size() != outTransforms.size()) return R::Err(EntityLifecycleError::InvalidArgument);
  if (guids.empty()) return R::Ok(std::monostate{});
  if (!worldAccess_ || !scene_) return R::Err(EntityLifecycleError::RuntimeError);
  const auto res = worldAccess_->getTransformsDirect(guids, outTransforms);
  if (res.isErr()) return R::Err(mapAccessError(res.error()));
  return R::Ok(std::monostate{});
}

Result<std::monostate, EntityLifecycleError> RuntimeApplication::setEntityTransformsBatch(
    std::span<const asset_system::EntityGuid> guids,
    std::span<const world::access::BulkTransformValue> transforms) {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (guids.size() != transforms.size()) return R::Err(EntityLifecycleError::InvalidArgument);
  if (guids.empty()) return R::Ok(std::monostate{});
  if (!worldAccess_ || !scene_) return R::Err(EntityLifecycleError::RuntimeError);
  if (worldAccess_->hasPending()) applyPendingWorldCommands();
  const auto res = worldAccess_->setTransformsDirect(guids, transforms);
  if (res.isErr()) return R::Err(mapAccessError(res.error()));
  return R::Ok(std::monostate{});
}

Result<std::monostate, EntityLifecycleError> RuntimeApplication::getEntityStatesBatch(
    std::span<const asset_system::EntityGuid> guids, std::span<std::uint8_t> outFlags,
    std::span<world::access::BulkTransformValue> outTransforms) const {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (guids.size() != outFlags.size()) return R::Err(EntityLifecycleError::InvalidArgument);
  if (!outTransforms.empty() && outTransforms.size() != guids.size()) {
    return R::Err(EntityLifecycleError::InvalidArgument);
  }
  if (guids.empty()) return R::Ok(std::monostate{});
  if (!worldAccess_ || !scene_) return R::Err(EntityLifecycleError::RuntimeError);

  const bool wantTransforms = !outTransforms.empty();
  for (std::size_t i = 0; i < guids.size(); ++i) {
    const auto& guid = guids[i];
    if (guid == asset_system::EntityGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
    const auto it = entityLifecycle_.find(guid);
    if (it != entityLifecycle_.end() && scene_->world.isValid(it->second.entityId)) {
      const bool active = !inactiveEntities_.contains(it->second.entityId);
      outFlags[i] = active ? 3u : 1u;
      if (wantTransforms) {
        const auto tr = scene_->world.get<world::Transform>(it->second.entityId);
        if (tr.isOk()) {
          const auto& v = tr.value();
          outTransforms[i] = world::access::BulkTransformValue{
              .localPosition = {v.localPosition.x, v.localPosition.y, v.localPosition.z},
              .localEulerAnglesRadians = {v.localEulerAnglesRadians.x, v.localEulerAnglesRadians.y,
                                          v.localEulerAnglesRadians.z},
              .localScale = {v.localScale.x, v.localScale.y, v.localScale.z},
          };
        } else {
          outTransforms[i] = world::access::BulkTransformValue{};
        }
      }
    } else if (worldAccess_->findEntity(guid)) {
      outFlags[i] = 3u;
      if (wantTransforms) {
        if (worldAccess_->getTransformsDirect(std::span{&guid, 1}, std::span{&outTransforms[i], 1}).isErr()) {
          outTransforms[i] = world::access::BulkTransformValue{};
        }
      }
    } else {
      outFlags[i] = 0u;
      if (wantTransforms) outTransforms[i] = world::access::BulkTransformValue{};
    }
  }
  return R::Ok(std::monostate{});
}

Result<std::monostate, EntityLifecycleError> RuntimeApplication::getEntityBindingStatesBatch(
    std::span<const asset_system::EntityGuid> guids,
    std::span<EntityBindingStateBatchItem> outStates) const {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (guids.size() != outStates.size()) return R::Err(EntityLifecycleError::InvalidArgument);
  if (guids.empty()) return R::Ok(std::monostate{});
  if (!worldAccess_ || !scene_) return R::Err(EntityLifecycleError::RuntimeError);

  for (std::size_t i = 0; i < guids.size(); ++i) {
    outStates[i] = EntityBindingStateBatchItem{};
    const auto& guid = guids[i];
    if (guid == asset_system::EntityGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);

    const auto it = entityLifecycle_.find(guid);
    if (it != entityLifecycle_.end()) {
      if (scene_->world.isValid(it->second.entityId)) {
        const bool active = !inactiveEntities_.contains(it->second.entityId);
        std::uint32_t flags = active ? 3u : 1u;
        outStates[i].generation = it->second.generation;

        const auto& parentGuid = it->second.parentGuid;
        if (parentGuid != asset_system::EntityGuid{}) {
          const auto parentIt = entityLifecycle_.find(parentGuid);
          if (parentIt != entityLifecycle_.end() && scene_->world.isValid(parentIt->second.entityId)) {
            flags |= (1u << 2);
            outStates[i].parentGuid = parentGuid;
            const auto wm = scene_->world.get<world::WorldMatrix>(parentIt->second.entityId);
            if (wm.isOk()) {
              flags |= (1u << 3);
              outStates[i].parentWorldColMajor = world::toColumnMajor(wm.value());
            }
          }
        }
        outStates[i].flags = flags;
      }
    } else if (worldAccess_->findEntity(guid)) {
      outStates[i].flags = 3u;
      outStates[i].generation = 1u;
    }
  }
  return R::Ok(std::monostate{});
}

Result<std::monostate, EntityLifecycleError> RuntimeApplication::executeLifecycleBatch(
    std::span<const LifecycleBatchOp> ops, std::span<std::uint8_t> outApplied) {
  using R = Result<std::monostate, EntityLifecycleError>;
  if (ops.size() != outApplied.size()) return R::Err(EntityLifecycleError::InvalidArgument);
  if (ops.empty()) return R::Ok(std::monostate{});
  if (!worldAccess_ || !scene_ || !device_ || !renderPipeline_) return R::Err(EntityLifecycleError::RuntimeError);
  if (worldAccess_->hasPending()) applyPendingWorldCommands();

  std::fill(outApplied.begin(), outApplied.end(), std::uint8_t{0});
  std::vector<asset_system::EntityGuid> batchGuids;
  std::vector<std::size_t> batchIndices;
  std::unordered_set<asset_system::EntityGuid, EntityGuidHash> seenInRun;
  std::vector<world::ecs::EntityId> destroyIds;

  std::size_t i = 0;
  while (i < ops.size()) {
    const LifecycleBatchOpKind kind = ops[i].kind;
    if (kind == LifecycleBatchOpKind::Spawn) {
      std::size_t j = i;
      while (j < ops.size() && ops[j].kind == LifecycleBatchOpKind::Spawn) ++j;
      batchGuids.clear();
      batchIndices.clear();
      seenInRun.clear();
      for (std::size_t k = i; k < j; ++k) {
        const LifecycleBatchOp& op = ops[k];
        if (op.entity == asset_system::EntityGuid{} || !isFiniteTransform(op.transform) ||
            (!op.meshGuid.has_value() && op.materialGuid.has_value())) {
          return R::Err(EntityLifecycleError::InvalidArgument);
        }
        if (worldAccess_->findEntity(op.entity) || seenInRun.contains(op.entity)) continue;
        if (op.meshGuid.has_value() && ensureCatalogMeshLoaded(*op.meshGuid).isErr()) continue;
        if (op.materialGuid.has_value() && ensureCatalogMaterialLoaded(*op.materialGuid).isErr()) continue;
        seenInRun.insert(op.entity);
        batchGuids.push_back(op.entity);
        batchIndices.push_back(k);
      }
      if (!batchGuids.empty()) {
        auto created = world::ecs::createEntities(scene_->world, batchGuids);
        if (created.isErr()) return R::Err(EntityLifecycleError::RuntimeError);
        const auto& map = created.value();
        entityLifecycle_.reserve(entityLifecycle_.size() + batchGuids.size());
        for (std::size_t idx = 0; idx < batchGuids.size(); ++idx) {
          const LifecycleBatchOp& op = ops[batchIndices[idx]];
          const auto foundId = map.find(op.entity);
          if (!foundId.has_value()) return R::Err(EntityLifecycleError::RuntimeError);
          const world::ecs::EntityId id = *foundId;
          const world::WorldMatrix wm = world::toWorldMatrix(composeLifecycleTrsColumnMajor(op.transform));
          if (scene_->world.add<world::Transform>(id, op.transform).isErr() ||
              scene_->world.add<world::WorldMatrix>(id, wm).isErr()) {
            return R::Err(EntityLifecycleError::RuntimeError);
          }
          if (op.meshGuid.has_value()) {
            world::Renderable rend{};
            rend.meshAsset = asset_system::assetKey(*op.meshGuid);
            if (op.materialGuid.has_value()) rend.materialAsset = asset_system::assetKey(*op.materialGuid);
            if (scene_->world.add<world::Renderable>(id, rend).isErr()) {
              return R::Err(EntityLifecycleError::RuntimeError);
            }
          }
          const std::uint64_t gen = nextEntityGeneration_++;
          entityLifecycle_[op.entity] = EntityLifecycleRecord{id, gen};
          if (!op.active) inactiveEntities_.insert(id);
          outApplied[batchIndices[idx]] = 1u;
        }
        worldAccess_->registerOwnerEntities(world::OwnerEntityBindings{&map});
      }
      i = j;
    } else if (kind == LifecycleBatchOpKind::Destroy) {
      std::size_t j = i;
      while (j < ops.size() && ops[j].kind == LifecycleBatchOpKind::Destroy) ++j;
      batchGuids.clear();
      destroyIds.clear();
      for (std::size_t k = i; k < j; ++k) {
        const LifecycleBatchOp& op = ops[k];
        if (op.entity == asset_system::EntityGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
        const auto it = entityLifecycle_.find(op.entity);
        if (it == entityLifecycle_.end()) continue;
        if (op.expectedGeneration != 0 && it->second.generation != op.expectedGeneration) continue;
        if (scene_->activeCamera.has_value() && *scene_->activeCamera == it->second.entityId) continue;
        const world::ecs::EntityId id = it->second.entityId;
        batchGuids.push_back(op.entity);
        destroyIds.push_back(id);
        entityLifecycle_.erase(it);
        outApplied[k] = 1u;
      }
      if (!destroyIds.empty()) {
        for (const world::ecs::EntityId id : destroyIds) {
          lodHost_.removeEntity(id);
          animationHost_.removeEntity(id);
          inactiveEntities_.erase(id);
          entityEmissiveOverrides_.erase(id);
          (void)scene_->world.destroyEntity(id);
        }
        worldAccess_->unregisterOwnerEntities(batchGuids);
      }
      i = j;
    } else if (kind == LifecycleBatchOpKind::SetActive) {
      const LifecycleBatchOp& op = ops[i];
      if (op.entity == asset_system::EntityGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
      const auto it = entityLifecycle_.find(op.entity);
      if (it != entityLifecycle_.end() &&
          (op.expectedGeneration == 0 || it->second.generation == op.expectedGeneration)) {
        if (op.active) inactiveEntities_.erase(it->second.entityId);
        else inactiveEntities_.insert(it->second.entityId);
        outApplied[i] = 1u;
      }
      ++i;
    } else if (kind == LifecycleBatchOpKind::CheckExists) {
      const LifecycleBatchOp& op = ops[i];
      if (op.entity == asset_system::EntityGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
      outApplied[i] = worldAccess_->findEntity(op.entity) ? 1u : 0u;
      ++i;
    } else {
      return R::Err(EntityLifecycleError::InvalidArgument);
    }
  }
  return R::Ok(std::monostate{});
}

void RuntimeApplication::pinMaterialTextures(const asset_system::MaterialAssetData& mat, AsyncAssetRequestRecord& rec) {
  const std::array<asset_system::AssetId, 13> slots{
      mat.textureAsset,      mat.normalMapTexture,     mat.emissiveTexture,     mat.metallicRoughnessMap,
      mat.occlusionMap,      mat.macroTintMap,         mat.layerAlbedoHeightAtlas, mat.layerNormalAtlas,
      mat.layerArmAtlas,     mat.splatWeightMap1,      mat.layerAlbedoHeightArray, mat.layerNormalArray,
      mat.layerArmArray};
  std::unordered_set<asset_system::AssetId> seen;
  for (const asset_system::AssetId texId : slots) {
    if (texId == 0 || !seen.insert(texId).second) continue;
    dynamicTexturePins_[texId]++;
    rec.pinnedTextures.push_back(texId);
  }
}

bool RuntimeApplication::commitDecodedMesh(DecodedMeshPayload& payload, AsyncAssetRequestRecord& rec) {
  if (!device_ || !renderPipeline_ || !payload.mesh.has_value()) return false;
  const asset_system::AssetId meshId = payload.assetId;
  if (!meshResourceMap_.contains(meshId)) {
    const auto& meshData = *payload.mesh;
    const auto& layout = renderPipeline_->shaders().minimalMesh.layout;
    auto created = meshData.indexType() == asset_system::MeshIndexType::Uint32
                       ? renderer::createMesh(*device_, layout, meshData.vertexBytes().data(),
                                              meshData.vertexBytes().size(), meshData.indices32().data(),
                                              static_cast<std::uint32_t>(meshData.indices32().size()),
                                              ATL_DEBUG_NAME("async_mesh:" + asset_system::toHexString(meshId)))
                       : renderer::createMesh(*device_, layout, meshData.vertexBytes().data(),
                                              meshData.vertexBytes().size(), meshData.indices().data(),
                                              static_cast<std::uint32_t>(meshData.indices().size()),
                                              ATL_DEBUG_NAME("async_mesh:" + asset_system::toHexString(meshId)));
    if (created.isErr()) return false;
    meshResourceMap_.emplace(meshId, std::move(created.value()));
    if (pickGeometryRetained_ && payload.pickGeometry.has_value()) {
      pickGeometry_.emplace(meshId, std::move(*payload.pickGeometry));
    }
    if (payload.skin.has_value() || !payload.clips.clips.empty()) {
      std::optional<asset_system::StaticMeshAssetData> bindMesh;
      if (payload.skin.has_value()) bindMesh = std::move(payload.mesh);
      animationHost_.registerMeshResource(meshId, std::move(payload.skin), std::move(bindMesh),
                                          std::move(payload.clips));
    }
  }
  dynamicMeshPins_[meshId]++;
  rec.pinnedMeshes.push_back(meshId);
  return true;
}

void RuntimeApplication::commitDecodedMaterial(DecodedMaterialPayload& payload, AsyncAssetRequestRecord& rec) {
  const asset_system::AssetId matId = payload.assetId;
  for (auto& [texId, texData] : payload.textures) {
    if (!sampledTextureResourceMap_.contains(texId) && !textureDataMap_.contains(texId)) {
      textureDataMap_.emplace(texId, std::move(texData));
    }
  }
  if (!materialDataMap_.contains(matId)) materialDataMap_.emplace(matId, payload.material);
  dynamicMaterialPins_[matId]++;
  rec.pinnedMaterials.push_back(matId);
  pinMaterialTextures(payload.material, rec);
}

Result<std::uint64_t, EntityLifecycleError> RuntimeApplication::beginAsyncAssetLoad(
    const asset_system::AssetGuid& assetGuid, AsyncAssetKind kind, bool cancelOnSceneSwitch) {
  using R = Result<std::uint64_t, EntityLifecycleError>;
  if (assetGuid == asset_system::AssetGuid{}) return R::Err(EntityLifecycleError::InvalidArgument);
  if (lifecycle_.state() == RuntimeLifecycleState::Failed || !device_ || !renderPipeline_ ||
      assetCatalogPath_.empty()) {
    return R::Err(EntityLifecycleError::RuntimeError);
  }

  const std::uint64_t reqId = nextAsyncRequestId_++;
  AsyncAssetRequestRecord rec{};
  rec.kind = kind;
  rec.guid = assetGuid;
  rec.sceneGeneration = sceneGeneration_;
  rec.cancelOnSceneSwitch = cancelOnSceneSwitch;

  const asset_system::AssetId assetId = asset_system::assetKey(assetGuid);
  switch (kind) {
    case AsyncAssetKind::Mesh:
      if (meshResourceMap_.contains(assetId)) {
        rec.status = AsyncAssetLoadStatus::Ready;
        dynamicMeshPins_[assetId]++;
        rec.pinnedMeshes.push_back(assetId);
        asyncRequests_.emplace(reqId, std::move(rec));
        return R::Ok(reqId);
      }
      break;
    case AsyncAssetKind::Material:
      if (const auto it = materialDataMap_.find(assetId); it != materialDataMap_.end()) {
        rec.status = AsyncAssetLoadStatus::Ready;
        dynamicMaterialPins_[assetId]++;
        rec.pinnedMaterials.push_back(assetId);
        pinMaterialTextures(it->second, rec);
        asyncRequests_.emplace(reqId, std::move(rec));
        return R::Ok(reqId);
      }
      break;
    case AsyncAssetKind::Scene:
      if (const auto preIt = preloadedScenes_.find(assetId); preIt != preloadedScenes_.end()) {
        rec.status = AsyncAssetLoadStatus::Ready;
        std::unordered_set<asset_system::AssetId> seenM, seenMat;
        for (std::size_t i = 0; i < preIt->second.nodeCount(); ++i) {
          const auto& node = preIt->second.node(i);
          if (!node.renderable.has_value()) continue;
          const asset_system::AssetId mId = node.renderable->meshAsset;
          if (seenM.insert(mId).second && meshResourceMap_.contains(mId)) {
            dynamicMeshPins_[mId]++;
            rec.pinnedMeshes.push_back(mId);
          }
          if (node.renderable->materialAsset.has_value()) {
            const asset_system::AssetId matId = *node.renderable->materialAsset;
            if (seenMat.insert(matId).second) {
              if (const auto matIt = materialDataMap_.find(matId); matIt != materialDataMap_.end()) {
                dynamicMaterialPins_[matId]++;
                rec.pinnedMaterials.push_back(matId);
                pinMaterialTextures(matIt->second, rec);
              }
            }
          }
        }
        asyncRequests_.emplace(reqId, std::move(rec));
        return R::Ok(reqId);
      }
      break;
  }

  if (!asyncAssetLoader_) {
    std::optional<rhi::VertexInputLayout> pickLayout;
    if (pickGeometryRetained_) pickLayout = renderPipeline_->shaders().minimalMesh.layout;
    asyncAssetLoader_ = std::make_unique<AsyncAssetLoader>(assetCatalogPath_, std::move(pickLayout));
  }
  rec.status = AsyncAssetLoadStatus::Pending;
  asyncRequests_.emplace(reqId, std::move(rec));
  asyncAssetLoader_->enqueue(reqId, kind, assetGuid, sceneGeneration_, cancelOnSceneSwitch);
  return R::Ok(reqId);
}

std::uint32_t RuntimeApplication::pumpAsyncAssetLoads(std::uint32_t maxCommits) {
  if (!asyncAssetLoader_) return 0u;
  std::uint32_t committed = 0u;
  const std::uint32_t limit = maxCommits == 0u ? 1024u : maxCommits;
  while (committed < limit) {
    auto batch = asyncAssetLoader_->popCompleted(1u);
    if (batch.empty()) break;
    CompletedAsyncAssetJob& job = batch[0];
    const auto it = asyncRequests_.find(job.requestId);
    if (it == asyncRequests_.end()) continue;
    AsyncAssetRequestRecord& rec = it->second;
    if (rec.status == AsyncAssetLoadStatus::Cancelled || rec.status == AsyncAssetLoadStatus::Released) continue;
    if (job.cancelled || (rec.cancelOnSceneSwitch && rec.sceneGeneration != sceneGeneration_)) {
      rec.status = AsyncAssetLoadStatus::Cancelled;
      continue;
    }
    if (!job.succeeded) {
      ATLANTIS_LOG_WARN("async asset load {} failed: {}", job.requestId, job.errorMessage);
      rec.status = AsyncAssetLoadStatus::Failed;
      continue;
    }

    bool ok = false;
    switch (job.kind) {
      case AsyncAssetKind::Mesh:
        if (job.meshPayload.has_value()) ok = commitDecodedMesh(*job.meshPayload, rec);
        break;
      case AsyncAssetKind::Material:
        if (job.materialPayload.has_value()) {
          commitDecodedMaterial(*job.materialPayload, rec);
          ok = true;
        }
        break;
      case AsyncAssetKind::Scene:
        if (job.scenePayload.has_value() && job.scenePayload->scene.has_value()) {
          ok = true;
          for (auto& mp : job.scenePayload->meshes) {
            if (!commitDecodedMesh(mp, rec)) {
              ok = false;
              break;
            }
          }
          if (ok) {
            for (auto& matp : job.scenePayload->materials) commitDecodedMaterial(matp, rec);
            preloadedScenes_.insert_or_assign(asset_system::assetKey(job.guid), std::move(*job.scenePayload->scene));
          } else {
            releaseAsyncPinsAndEvictUnused(rec);
          }
        }
        break;
    }
    rec.status = ok ? AsyncAssetLoadStatus::Ready : AsyncAssetLoadStatus::Failed;
    if (ok) ++committed;
  }
  return committed;
}

AsyncAssetLoadStatus RuntimeApplication::asyncAssetLoadStatus(std::uint64_t requestId) const noexcept {
  const auto it = asyncRequests_.find(requestId);
  if (it == asyncRequests_.end()) return AsyncAssetLoadStatus::Invalid;
  const AsyncAssetLoadStatus st = it->second.status;
  if (st == AsyncAssetLoadStatus::Pending && asyncAssetLoader_ && asyncAssetLoader_->isInFlightLoading(requestId)) {
    return AsyncAssetLoadStatus::Loading;
  }
  return st;
}

bool RuntimeApplication::cancelAsyncAssetLoad(std::uint64_t requestId) {
  const auto it = asyncRequests_.find(requestId);
  if (it == asyncRequests_.end()) return false;
  AsyncAssetRequestRecord& rec = it->second;
  if (rec.status != AsyncAssetLoadStatus::Pending && rec.status != AsyncAssetLoadStatus::Loading) return false;
  if (asyncAssetLoader_) (void)asyncAssetLoader_->cancelInFlight(requestId);
  rec.status = AsyncAssetLoadStatus::Cancelled;
  return true;
}

void RuntimeApplication::releaseAsyncPinsAndEvictUnused(AsyncAssetRequestRecord& rec) {
  std::vector<asset_system::AssetId> candidateMeshes;
  for (const asset_system::AssetId id : rec.pinnedMeshes) {
    if (auto it = dynamicMeshPins_.find(id); it != dynamicMeshPins_.end()) {
      if (it->second <= 1u) {
        dynamicMeshPins_.erase(it);
        candidateMeshes.push_back(id);
      } else {
        --(it->second);
      }
    }
  }
  rec.pinnedMeshes.clear();

  std::vector<asset_system::AssetId> candidateMaterials;
  for (const asset_system::AssetId id : rec.pinnedMaterials) {
    if (auto it = dynamicMaterialPins_.find(id); it != dynamicMaterialPins_.end()) {
      if (it->second <= 1u) {
        dynamicMaterialPins_.erase(it);
        candidateMaterials.push_back(id);
      } else {
        --(it->second);
      }
    }
  }
  rec.pinnedMaterials.clear();

  std::vector<asset_system::AssetId> candidateTextures;
  for (const asset_system::AssetId id : rec.pinnedTextures) {
    if (auto it = dynamicTexturePins_.find(id); it != dynamicTexturePins_.end()) {
      if (it->second <= 1u) {
        dynamicTexturePins_.erase(it);
        candidateTextures.push_back(id);
      } else {
        --(it->second);
      }
    }
  }
  rec.pinnedTextures.clear();

  if (candidateMeshes.empty() && candidateMaterials.empty() && candidateTextures.empty()) return;

  // Never evict an asset still referenced by a live Renderable entity in the current scene.
  std::unordered_set<asset_system::AssetId> liveMeshes;
  std::unordered_set<asset_system::AssetId> liveMaterials;
  if (scene_) {
    for (const auto& [guid, life] : entityLifecycle_) {
      if (!scene_->world.isValid(life.entityId)) continue;
      if (const auto rend = scene_->world.get<world::Renderable>(life.entityId); rend.isOk()) {
        liveMeshes.insert(rend.value().meshAsset);
        if (rend.value().materialAsset.has_value()) liveMaterials.insert(*rend.value().materialAsset);
      }
    }
  }

  std::vector<asset_system::AssetId> evictMeshes;
  for (const asset_system::AssetId id : candidateMeshes) {
    if (!dynamicMeshPins_.contains(id) && !lodMeshPins_.contains(id) && !liveMeshes.contains(id) &&
        meshResourceMap_.contains(id)) {
      evictMeshes.push_back(id);
    }
  }
  std::vector<asset_system::AssetId> evictMaterials;
  for (const asset_system::AssetId id : candidateMaterials) {
    if (!dynamicMaterialPins_.contains(id) && !liveMaterials.contains(id) &&
        (materialDataMap_.contains(id) || materialResourceMap_.contains(id))) {
      evictMaterials.push_back(id);
    }
  }

  // Wait GPU idle only when actually destroying resident GPU resources.
  bool touchesGpu = !evictMeshes.empty();
  for (const asset_system::AssetId id : evictMaterials) {
    if (materialResourceMap_.contains(id) || samplerResourceMap_.contains(id)) touchesGpu = true;
  }
  std::vector<asset_system::AssetId> evictTextures;
  if (!candidateTextures.empty()) {
    std::unordered_set<asset_system::AssetId> evictedMatSet(evictMaterials.begin(), evictMaterials.end());
    std::unordered_set<asset_system::AssetId> keptTextures;
    for (const auto& [matId, mat] : materialDataMap_) {
      if (evictedMatSet.contains(matId)) continue;
      if (mat.textureAsset != 0) keptTextures.insert(mat.textureAsset);
      if (mat.normalMapTexture != 0) keptTextures.insert(mat.normalMapTexture);
      if (mat.emissiveTexture != 0) keptTextures.insert(mat.emissiveTexture);
      if (mat.metallicRoughnessMap != 0) keptTextures.insert(mat.metallicRoughnessMap);
      if (mat.occlusionMap != 0) keptTextures.insert(mat.occlusionMap);
    }
    for (const asset_system::AssetId id : candidateTextures) {
      if (!dynamicTexturePins_.contains(id) && !keptTextures.contains(id) &&
          (textureDataMap_.contains(id) || sampledTextureResourceMap_.contains(id))) {
        evictTextures.push_back(id);
        if (sampledTextureResourceMap_.contains(id)) touchesGpu = true;
      }
    }
  }

  if (touchesGpu && device_) (void)device_->waitIdle();
  for (const asset_system::AssetId id : evictMaterials) {
    materialResourceMap_.erase(id);
    samplerResourceMap_.erase(id);
    materialDataMap_.erase(id);
  }
  for (const asset_system::AssetId id : evictTextures) {
    sampledTextureResourceMap_.erase(id);
    textureDataMap_.erase(id);
  }
  for (const asset_system::AssetId id : evictMeshes) {
    animationHost_.unregisterMeshResource(id);
    pickGeometry_.erase(id);
    meshResourceMap_.erase(id);
  }
}

bool RuntimeApplication::releaseAsyncAsset(std::uint64_t requestId) {
  const auto it = asyncRequests_.find(requestId);
  if (it == asyncRequests_.end()) return false;
  AsyncAssetRequestRecord& rec = it->second;
  if (rec.status == AsyncAssetLoadStatus::Released) return false;
  if (rec.status == AsyncAssetLoadStatus::Pending || rec.status == AsyncAssetLoadStatus::Loading) {
    if (asyncAssetLoader_) (void)asyncAssetLoader_->cancelInFlight(requestId);
    rec.status = AsyncAssetLoadStatus::Released;
    return true;
  }
  if (rec.status == AsyncAssetLoadStatus::Ready) {
    if (rec.kind == AsyncAssetKind::Scene) {
      const asset_system::AssetId sceneId = asset_system::assetKey(rec.guid);
      bool stillPinnedByOther = false;
      for (const auto& [otherId, other] : asyncRequests_) {
        if (otherId != requestId && other.kind == AsyncAssetKind::Scene &&
            other.status == AsyncAssetLoadStatus::Ready && other.guid == rec.guid) {
          stillPinnedByOther = true;
          break;
        }
      }
      if (!stillPinnedByOther) preloadedScenes_.erase(sceneId);
    }
    releaseAsyncPinsAndEvictUnused(rec);
  }
  rec.status = AsyncAssetLoadStatus::Released;
  return true;
}

void RuntimeApplication::cancelSceneScopedAsyncLoadsOnSwap() {
  for (auto& [id, rec] : asyncRequests_) {
    if (!rec.cancelOnSceneSwitch) continue;
    if (rec.status == AsyncAssetLoadStatus::Pending || rec.status == AsyncAssetLoadStatus::Loading) {
      if (asyncAssetLoader_) (void)asyncAssetLoader_->cancelInFlight(id);
      rec.status = AsyncAssetLoadStatus::Cancelled;
    } else if (rec.status == AsyncAssetLoadStatus::Ready) {
      for (const asset_system::AssetId mid : rec.pinnedMeshes) {
        if (auto it = dynamicMeshPins_.find(mid); it != dynamicMeshPins_.end()) {
          if (it->second <= 1u) dynamicMeshPins_.erase(it);
          else --(it->second);
        }
      }
      for (const asset_system::AssetId mid : rec.pinnedMaterials) {
        if (auto it = dynamicMaterialPins_.find(mid); it != dynamicMaterialPins_.end()) {
          if (it->second <= 1u) dynamicMaterialPins_.erase(it);
          else --(it->second);
        }
      }
      for (const asset_system::AssetId tid : rec.pinnedTextures) {
        if (auto it = dynamicTexturePins_.find(tid); it != dynamicTexturePins_.end()) {
          if (it->second <= 1u) dynamicTexturePins_.erase(it);
          else --(it->second);
        }
      }
      rec.pinnedMeshes.clear();
      rec.pinnedMaterials.clear();
      rec.pinnedTextures.clear();
      rec.status = AsyncAssetLoadStatus::Released;
    }
  }
}

bool RuntimeApplication::isAssetResident(const asset_system::AssetGuid& assetGuid,
                                         AsyncAssetKind kind) const noexcept {
  if (assetGuid == asset_system::AssetGuid{}) return false;
  const asset_system::AssetId id = asset_system::assetKey(assetGuid);
  switch (kind) {
    case AsyncAssetKind::Mesh:
      return meshResourceMap_.contains(id);
    case AsyncAssetKind::Material:
      return materialDataMap_.contains(id);
    case AsyncAssetKind::Scene:
      return preloadedScenes_.contains(id) || sceneGuid_ == assetGuid;
  }
  return false;
}

}  // namespace atlantis::runtime
