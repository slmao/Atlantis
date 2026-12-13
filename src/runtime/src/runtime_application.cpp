#include "temporal_reprojection.h"
#if defined(ATLANTIS_OPAQUE_PROBE) || defined(ATLANTIS_DEFERRED_FRAME)
#include "deferred_opaque_probe.h"
#include "deferred_probe_math.h"
#endif
#include <bit>
#include <atlantis/runtime/runtime_application.h>

#include <atlantis/assert.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/load_environment.h>
#include <atlantis/asset_system/load_texture.h>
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

#include "scene_picking.h"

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

struct FullscreenShaderPair {
  std::vector<std::uint32_t> vertexSpirv;
  std::vector<std::uint32_t> fragmentSpirv;
  VertexInputLayout vertexInputLayout;
};
std::optional<FullscreenShaderPair> loadFullscreenShaderPair(const std::string& vertexSpirvPath,
    const std::string& vertexReflectionPath, const std::string& fragmentSpirvPath) {
  auto vertexSpirv = loadSpirvFile(vertexSpirvPath);
  auto fragmentSpirv = loadSpirvFile(fragmentSpirvPath);
  auto vertexReflection = loadReflectionMetadata(vertexReflectionPath);
  if (!vertexSpirv.has_value() || !fragmentSpirv.has_value() || vertexReflection.isErr()) return std::nullopt;
  auto layout = outputTransformVertexLayout(vertexReflection.value());
  if (!layout.has_value()) return std::nullopt;
  return FullscreenShaderPair{std::move(*vertexSpirv), std::move(*fragmentSpirv), std::move(*layout)};
}

}  // namespace

std::optional<RuntimeApplication::RenderLookBloomPipelines>
RuntimeApplication::createRenderLookBloomPipelines(const BootstrapConfig& config) {
  const auto down = loadFullscreenShaderPair(config.bloomDownsampleVertexShaderSpirvPath,
      config.bloomDownsampleVertexShaderReflectionPath, config.bloomDownsampleFragmentShaderSpirvPath);
  const auto up = loadFullscreenShaderPair(config.bloomUpsampleVertexShaderSpirvPath,
      config.bloomUpsampleVertexShaderReflectionPath, config.bloomUpsampleFragmentShaderSpirvPath);
  const auto composite = loadFullscreenShaderPair(config.bloomCompositeVertexShaderSpirvPath,
      config.bloomCompositeVertexShaderReflectionPath, config.bloomCompositeFragmentShaderSpirvPath);
  if (!down || !up || !composite) return std::nullopt;
  RenderLookBloomPipelines result;
  for (std::size_t i = 0; i < result.size(); ++i) {
    const auto pass = renderer::bloomPipelineShaderPair(i);
    const auto& shaders = pass == renderer::BloomShaderPair::Downsample ? *down :
        pass == renderer::BloomShaderPair::Upsample ? *up : *composite;
    auto pipeline = device_->createPipeline(
        {.vertexShader = {.spirvWords = shaders.vertexSpirv.data(), .wordCount = shaders.vertexSpirv.size()},
         .fragmentShader = {.spirvWords = shaders.fragmentSpirv.data(), .wordCount = shaders.fragmentSpirv.size()},
         .vertexInputLayout = shaders.vertexInputLayout,
         .colorFormat = rhi::HdrFormat::Rgba16Float,
         .pushConstantSizeBytes = 16,
         .sampledTextureBindingCount = renderer::bloomPipelineSamplerCount(i),
         .hasCameraUniformBinding = false,
         .hasDepthAttachment = false,
         .isolatedBindingsOnly = true,
         .debugName = ATL_DEBUG_NAME("look_capture_bloom")});
    if (pipeline.isErr()) return std::nullopt;
    result[i] = std::move(pipeline.value());
  }
  return result;
}

RuntimeApplication::RuntimeApplication(PlatformSession&& session) noexcept
    : platformSession_(std::move(session)) {}

RuntimeApplication::~RuntimeApplication() { shutdown(); }

atlantis::Result<std::monostate, RuntimeInitError> RuntimeApplication::initializeSteps(
    const BootstrapConfig& launch) {
  using InitResult = Result<std::monostate, RuntimeInitError>;
  BootstrapConfig config = launch;
  renderPathRequest_ = config.renderPath;
#ifdef ATLANTIS_DEFERRED_FRAME
  if (renderPathRequest_ == RenderPath::Deferred)
    deferredShaderDirectory_ = config.deferredShaderDirectory;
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
  vertexSpirv_ = std::move(vertexSpirvOpt.value());
  fragmentSpirv_ = std::move(fragmentSpirvOpt.value());
  vertexInputLayout_ = std::move(layoutOpt.value());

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
  unlitTexturedVertexSpirv_ = std::move(unlitTexturedVertexSpirvOpt.value());
  unlitTexturedFragmentSpirv_ = std::move(unlitTexturedFragmentSpirvOpt.value());
  unlitTexturedVertexInputLayout_ = std::move(unlitTexturedLayoutOpt.value());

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
  litTexturedVertexSpirv_ = std::move(litTexturedVertexSpirvOpt.value());
  litTexturedFragmentSpirv_ = std::move(litTexturedFragmentSpirvOpt.value());
  litTexturedVertexInputLayout_ = std::move(litTexturedLayoutOpt.value());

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
  pbrDirectLitVertexSpirv_ = std::move(pbrDirectLitVertexSpirvOpt.value());
  pbrDirectLitFragmentSpirv_ = std::move(pbrDirectLitFragmentSpirvOpt.value());
  pbrDirectLitVertexInputLayout_ = std::move(pbrDirectLitLayoutOpt.value());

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
  pbrDirectLitNormalMapVertexSpirv_ = std::move(pbrDirectLitNormalMapVertexSpirvOpt.value());
  pbrDirectLitNormalMapFragmentSpirv_ = std::move(pbrDirectLitNormalMapFragmentSpirvOpt.value());
  pbrDirectLitNormalMapVertexInputLayout_ = std::move(pbrDirectLitNormalMapLayoutOpt.value());

  for (const auto& [path, target] : {
           std::pair{&config.pbrIblOcclusionFragmentShaderSpirvPath, &occlusionFragmentSpirv_},
           std::pair{&config.pbrIblOcclusionPackedFragmentShaderSpirvPath, &occlusionPackedFragmentSpirv_},
           std::pair{&config.pbrIblOcclusionNormalFragmentShaderSpirvPath, &occlusionNormalFragmentSpirv_},
           std::pair{&config.pbrIblOcclusionNormalPackedFragmentShaderSpirvPath, &occlusionNormalPackedFragmentSpirv_},
           std::pair{&config.pbrDirectLitMetallicRoughnessFragmentShaderSpirvPath, &packedFragmentSpirv_},
           std::pair{&config.pbrDirectLitNormalMapMetallicRoughnessFragmentShaderSpirvPath, &packedNormalFragmentSpirv_}}) {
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
    pbrIblVertexSpirv_ = std::move(pbrIblVertexSpirvOpt.value());
    pbrIblFragmentSpirv_ = std::move(pbrIblFragmentSpirvOpt.value());
    pbrIblVertexInputLayout_ = std::move(pbrIblLayoutOpt.value());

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
    pbrIblNormalMapVertexSpirv_ = std::move(pbrIblNormalMapVertexSpirvOpt.value());
    pbrIblNormalMapFragmentSpirv_ = std::move(pbrIblNormalMapFragmentSpirvOpt.value());
    pbrIblNormalMapVertexInputLayout_ = std::move(pbrIblNormalMapLayoutOpt.value());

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
      pbrClearcoatIblVertexSpirv_ = std::move(pbrClearcoatIblVertexSpirvOpt.value());
      pbrClearcoatIblFragmentSpirv_ = std::move(pbrClearcoatIblFragmentSpirvOpt.value());
      pbrClearcoatIblVertexInputLayout_ = std::move(pbrClearcoatIblLayoutOpt.value());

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
      pbrClearcoatIblNormalMapVertexSpirv_ = std::move(pbrClearcoatIblNormalMapVertexSpirvOpt.value());
      pbrClearcoatIblNormalMapFragmentSpirv_ = std::move(pbrClearcoatIblNormalMapFragmentSpirvOpt.value());
      pbrClearcoatIblNormalMapVertexInputLayout_ = std::move(pbrClearcoatIblNormalMapLayoutOpt.value());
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
      pbrSheenIblVertexSpirv_ = std::move(pbrSheenIblVertexSpirvOpt.value());
      pbrSheenIblFragmentSpirv_ = std::move(pbrSheenIblFragmentSpirvOpt.value());
      pbrSheenIblVertexInputLayout_ = std::move(pbrSheenIblLayoutOpt.value());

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
      pbrSheenIblNormalMapVertexSpirv_ = std::move(pbrSheenIblNormalMapVertexSpirvOpt.value());
      pbrSheenIblNormalMapFragmentSpirv_ = std::move(pbrSheenIblNormalMapFragmentSpirvOpt.value());
      pbrSheenIblNormalMapVertexInputLayout_ = std::move(pbrSheenIblNormalMapLayoutOpt.value());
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
      pbrAnisotropicIblVertexSpirv_ = std::move(pbrAnisotropicIblVertexSpirvOpt.value());
      pbrAnisotropicIblFragmentSpirv_ = std::move(pbrAnisotropicIblFragmentSpirvOpt.value());
      pbrAnisotropicIblVertexInputLayout_ = std::move(pbrAnisotropicIblLayoutOpt.value());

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
      pbrAnisotropicIblNormalMapVertexSpirv_ = std::move(pbrAnisotropicIblNormalMapVertexSpirvOpt.value());
      pbrAnisotropicIblNormalMapFragmentSpirv_ = std::move(pbrAnisotropicIblNormalMapFragmentSpirvOpt.value());
      pbrAnisotropicIblNormalMapVertexInputLayout_ = std::move(pbrAnisotropicIblNormalMapLayoutOpt.value());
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
    skyVertexSpirv_ = std::move(skyVertexSpirvOpt.value());
    skyFragmentSpirv_ = std::move(skyFragmentSpirvOpt.value());
    skyVertexInputLayout_ = std::move(skyLayoutOpt.value());
  }

  // Step 2f (Plan 0024 Milestone 6, ADR-0068 D-6): the output-transform
  // built-in shader pairs -- the two output-transform variants -- same
  // shape as step 2d above, mirrored exactly, except the vertex layout
  // is resolved via outputTransformVertexLayout() (the fixed
  // fullscreen-triangle schema), not a MaterialKind-specific mesh
  // schema.
  shadowGradeUnormFragmentSpirvPath_ = config.shadowGradeUnormFragmentSpirvPath;
  shadowGradeSrgbFragmentSpirvPath_ = config.shadowGradeSrgbFragmentSpirvPath;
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
  outputTransformUnormVertexSpirv_ = std::move(outputTransformUnormVertexSpirvOpt.value());
  outputTransformUnormFragmentSpirv_ = std::move(outputTransformUnormFragmentSpirvOpt.value());
  outputTransformUnormVertexInputLayout_ = std::move(outputTransformUnormLayoutOpt.value());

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
  outputTransformSrgbVertexSpirv_ = std::move(outputTransformSrgbVertexSpirvOpt.value());
  outputTransformSrgbFragmentSpirv_ = std::move(outputTransformSrgbFragmentSpirvOpt.value());
  outputTransformSrgbVertexInputLayout_ = std::move(outputTransformSrgbLayoutOpt.value());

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
  const std::vector<std::uint32_t> shadowCastVertexSpirv = std::move(shadowCastVertexSpirvOpt.value());
  const std::vector<std::uint32_t> shadowCastFragmentSpirv = std::move(shadowCastFragmentSpirvOpt.value());
  const VertexInputLayout shadowCastVertexInputLayout = std::move(shadowCastLayoutOpt.value());
  // Plan 0066 P4: the selection mask reads the scene meshes through the same layout.
  meshPositionVertexLayout_ = shadowCastVertexInputLayout;

  // Step 2h (Plan 0044 P9): the three bloom shader pairs -- only when
  // configured (all twelve paths; validateBloomBootstrapConfig() above
  // ruled out a partial set), each on the fullscreen-triangle schema the
  // output-transform pairs use. Local, like the shadow-casting pair: the
  // Pipelines are built once, below, and never rebuilt.
  std::optional<FullscreenShaderPair> bloomDownsampleShaders;
  std::optional<FullscreenShaderPair> bloomUpsampleShaders;
  std::optional<FullscreenShaderPair> bloomCompositeShaders;
  if (hasBloomShaderPaths(config)) {
    bloomDownsampleShaders =
        loadFullscreenShaderPair(config.bloomDownsampleVertexShaderSpirvPath,
                                 config.bloomDownsampleVertexShaderReflectionPath, config.bloomDownsampleFragmentShaderSpirvPath);
    bloomUpsampleShaders =
        loadFullscreenShaderPair(config.bloomUpsampleVertexShaderSpirvPath,
                                 config.bloomUpsampleVertexShaderReflectionPath, config.bloomUpsampleFragmentShaderSpirvPath);
    bloomCompositeShaders = loadFullscreenShaderPair(config.bloomCompositeVertexShaderSpirvPath,
                                                     config.bloomCompositeVertexShaderReflectionPath,
                                                     config.bloomCompositeFragmentShaderSpirvPath);
    if (!bloomDownsampleShaders || !bloomUpsampleShaders || !bloomCompositeShaders) {
      ATLANTIS_LOG_ERROR("Failed to load the configured bloom shader pairs");
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShaderLoadFailed);
    }
  }

  // Step 3: Device.
  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = config.applicationName, .enableValidationLayers = config.enableValidationLayers});
  if (deviceResult.isErr()) {
    ATLANTIS_LOG_ERROR("createDevice() failed: {}", deviceCreateErrorMessage(deviceResult.error()));
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::DeviceCreateFailed);
  }
  device_ = std::move(deviceResult.value());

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

  // Step 4b (Plan 0024 Milestone 6, ADR-0068 D-6): the output-transform
  // pass's own fixed, never-scene-content fullscreen-triangle geometry
  // and Sampler -- format/extent-independent (unlike hdrColorTarget_/
  // outputTransform*Pipeline_ below), so created once here, alongside
  // cameraBuffer_ immediately above, never resized or recreated.
  // Mirrors createMesh()'s own createBuffer()+memcpy() pattern
  // (mesh.cpp) inline, since RuntimeApplication needs the vertex/index
  // Buffers as two separate members (Renderer::drawFrame()'s own
  // signature, Milestone 5), not bundled into a Mesh.
  const float fullscreenTriangleVertices[6] = {
      -1.0f, -1.0f,  // NDC (-1,-1)
      3.0f,  -1.0f,  // NDC (3,-1) -- deliberately off-screen, covers the full viewport with 3 vertices
      -1.0f, 3.0f,   // NDC (-1,3) -- deliberately off-screen
  };
  auto fullscreenTriangleVertexBufferResult = device_->createBuffer(
      {.purpose = BufferPurpose::Vertex,
       .sizeBytes = sizeof(fullscreenTriangleVertices),
       .debugName = ATL_DEBUG_NAME("fullscreen_triangle_vb")});
  if (fullscreenTriangleVertexBufferResult.isErr()) {
    ATLANTIS_LOG_ERROR("createBuffer() (fullscreen-triangle vertex) failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(
        RuntimeInitError::FullscreenTriangleVertexBufferCreateFailed);
  }
  fullscreenTriangleVertexBuffer_ = std::move(fullscreenTriangleVertexBufferResult.value());
  std::memcpy(fullscreenTriangleVertexBuffer_->mappedData(), fullscreenTriangleVertices,
              sizeof(fullscreenTriangleVertices));

  const std::uint16_t fullscreenTriangleIndices[3] = {0, 1, 2};
  auto fullscreenTriangleIndexBufferResult = device_->createBuffer(
      {.purpose = BufferPurpose::Index,
       .sizeBytes = sizeof(fullscreenTriangleIndices),
       .debugName = ATL_DEBUG_NAME("fullscreen_triangle_ib")});
  if (fullscreenTriangleIndexBufferResult.isErr()) {
    ATLANTIS_LOG_ERROR("createBuffer() (fullscreen-triangle index) failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(
        RuntimeInitError::FullscreenTriangleIndexBufferCreateFailed);
  }
  fullscreenTriangleIndexBuffer_ = std::move(fullscreenTriangleIndexBufferResult.value());
  std::memcpy(fullscreenTriangleIndexBuffer_->mappedData(), fullscreenTriangleIndices,
              sizeof(fullscreenTriangleIndices));

  auto outputTransformSamplerResult =
      device_->createSampler({.filter = atlantis::rhi::Filter::Linear,
                              .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
                              .debugName = ATL_DEBUG_NAME("output_transform_sampler")});
  if (outputTransformSamplerResult.isErr()) {
    ATLANTIS_LOG_ERROR("createSampler() (output-transform) failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::OutputTransformSamplerCreateFailed);
  }
  outputTransformSampler_ = std::move(outputTransformSamplerResult.value());

  // Step 4c (ADR-0068 D-4, correction discovered during Implementation
  // -- Human Review direction, chat, 2026-09-01): fallbackMaterial_'s
  // own Pipeline now targets the fixed HdrFormat::Rgba16Float, never
  // the caller's real, negotiated Format -- exactly like every other
  // geometry Pipeline (material_realization.cpp). It therefore no
  // longer has ANY dependency on a real swapchain/offscreen format,
  // and does not need to wait for the first SurfaceCreated the way it
  // used to: created once, here, alongside cameraBuffer_ above, fatal
  // on error (mirrors cameraBuffer_'s own identical treatment). D-4's
  // own text is explicit that geometry Pipelines -- fallbackMaterial_
  // included -- "no longer participate in format-change rebuild" at
  // all; the former per-format rebuild this member used to go through
  // (rebuildMaterialsForFormatChange(), Plan 0018 Section P13) is
  // retired together with this change -- see that function's own
  // removal, material_realization.h/.cpp.
  auto fallbackMaterialResult = createMaterial(
      *device_, {.vertexShader = {.spirvWords = vertexSpirv_.data(), .wordCount = vertexSpirv_.size()},
                 .fragmentShader = {.spirvWords = fragmentSpirv_.data(), .wordCount = fragmentSpirv_.size()},
                 .vertexInputLayout = vertexInputLayout_,
                 .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
                 .depthFormat = DepthFormat::D32Sfloat,
                 .pushConstantSizeBytes = sizeof(float) * 16});
  if (fallbackMaterialResult.isErr()) {
    ATLANTIS_LOG_ERROR("createMaterial() (fallback) failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::FallbackMaterialCreateFailed);
  }
  fallbackMaterial_ = std::make_unique<atlantis::renderer::Material>(std::move(fallbackMaterialResult.value()));

  // Step 4d (Plan 0026 Milestone 3, ADR-0071 P3/P5): the sky Pipeline --
  // created once, here, only when an environment is configured, mirroring
  // fallbackMaterial_'s own "no real Format/extent dependency, created at
  // startup" reasoning immediately above. A raw Device::createPipeline()
  // call, never a Material: the sky has no push constant and no
  // per-DrawItem mesh.
  if (hasEnvironment) {
    auto skyPipelineResult = device_->createPipeline(
        {.vertexShader = {.spirvWords = skyVertexSpirv_.data(), .wordCount = skyVertexSpirv_.size()},
         .fragmentShader = {.spirvWords = skyFragmentSpirv_.data(), .wordCount = skyFragmentSpirv_.size()},
         .vertexInputLayout = skyVertexInputLayout_,
         .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
         .depthFormat = DepthFormat::D32Sfloat,
         .sampledTextureBindingCount = 1,
         .hasDepthAttachment = true,
         .depthWriteEnabled = false,
         .debugName = ATL_DEBUG_NAME("pipeline:sky")});
    if (skyPipelineResult.isErr()) {
      ATLANTIS_LOG_ERROR("createPipeline() (sky) failed");
      lifecycle_.markFailed();
      return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::SkyPipelineCreateFailed);
    }
    skyPipeline_ = std::move(skyPipelineResult.value());
  }

  // Step 4e (Plan 0027 Milestone 8, ADR-0072 D-1/P1/P4): the directional
  // shadow map's own resources -- created once, here, unconditionally
  // (unlike skyPipeline_ immediately above, which is gated on
  // hasEnvironment), mirroring skyPipeline_'s own "no real Format/extent
  // dependency, created at startup" reasoning. No drawFrame() parameter
  // is touched yet (Milestone 9) -- these four resources are only
  // constructed and destroyed by this Milestone.
  auto shadowMapResult = device_->createShadowMap(
      {.extent = {.width = 1024, .height = 1024}, .debugName = ATL_DEBUG_NAME("shadow_map")});
  if (shadowMapResult.isErr()) {
    ATLANTIS_LOG_ERROR("createShadowMap() failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShadowMapCreateFailed);
  }
  shadowMap_ = std::move(shadowMapResult.value());

  auto shadowMapSamplerResult =
      device_->createSampler({.filter = atlantis::rhi::Filter::Nearest,
                              .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
                              .debugName = ATL_DEBUG_NAME("shadow_map_sampler")});
  if (shadowMapSamplerResult.isErr()) {
    ATLANTIS_LOG_ERROR("createSampler() (shadow map) failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShadowSamplerCreateFailed);
  }
  shadowMapSampler_ = std::move(shadowMapSamplerResult.value());

  auto shadowCastPipelineResult = device_->createPipeline(
      {.vertexShader = {.spirvWords = shadowCastVertexSpirv.data(), .wordCount = shadowCastVertexSpirv.size()},
       .fragmentShader = {.spirvWords = shadowCastFragmentSpirv.data(), .wordCount = shadowCastFragmentSpirv.size()},
       .vertexInputLayout = shadowCastVertexInputLayout,
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(float) * 16,
       .sampledTextureBindingCount = 0,
       .hasCameraUniformBinding = true,
       .hasDepthAttachment = true,
       .depthWriteEnabled = true,
       .hasColorAttachment = false,
       .debugName = ATL_DEBUG_NAME("pipeline:shadow_cast")});
  if (shadowCastPipelineResult.isErr()) {
    ATLANTIS_LOG_ERROR("createPipeline() (shadow-cast) failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::ShadowCastPipelineCreateFailed);
  }
  shadowCastPipeline_ = std::move(shadowCastPipelineResult.value());
  localShadowShaderDirectory_ = std::filesystem::path(config.shadowCastVertexShaderSpirvPath).parent_path().parent_path() /
                                "local_shadow";

  // Step 4f (Plan 0044 P9, ruling Q5): the bloom Pipelines, created
  // by this composition root like every other Pipeline -- no camera
  // uniform, no depth attachment, HdrFormat::Rgba16Float color, a 16-byte
  // push-constant block (renderer::Bloom*PushConstants), and one sampler
  // (downsample) or two (upsample, composite) from binding 0.
  if (bloomDownsampleShaders.has_value()) {
    const auto createBloomPipeline = [this](const FullscreenShaderPair& shaders, std::uint32_t samplerCount, std::string_view debugName) {
      return device_->createPipeline(
          {.vertexShader = {.spirvWords = shaders.vertexSpirv.data(), .wordCount = shaders.vertexSpirv.size()},
           .fragmentShader = {.spirvWords = shaders.fragmentSpirv.data(), .wordCount = shaders.fragmentSpirv.size()},
           .vertexInputLayout = shaders.vertexInputLayout,
           .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
           .pushConstantSizeBytes = 16,
           .sampledTextureBindingCount = samplerCount,
           .hasCameraUniformBinding = false,
           .hasDepthAttachment = false,
           .debugName = debugName});
    };
    // ADR-0092 Accepted Correction 2026-09-25: twelve instances, one per
    // pass, from the three shader pairs.
    for (std::size_t i = 0; i < atlantis::renderer::kBloomPipelineCount; ++i) {
      const auto pair = atlantis::renderer::bloomPipelineShaderPair(i);
      const FullscreenShaderPair& shaders = pair == atlantis::renderer::BloomShaderPair::Downsample
                                                ? *bloomDownsampleShaders
                                                : (pair == atlantis::renderer::BloomShaderPair::Upsample
                                                       ? *bloomUpsampleShaders
                                                       : *bloomCompositeShaders);
      auto result = createBloomPipeline(shaders, atlantis::renderer::bloomPipelineSamplerCount(i),
                                        ATL_DEBUG_NAME("pipeline:bloom_" + std::to_string(i)));
      if (result.isErr()) {
        ATLANTIS_LOG_ERROR("createPipeline() (bloom, instance {}) failed", i);
        lifecycle_.markFailed();
        return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::BloomPipelineCreateFailed);
      }
      bloomPipelines_[i] = std::move(result.value());
    }
  }

  // The shadow-casting pass's own dedicated light-space uniform Buffer
  // (P5): 128 bytes (view + projection only) -- deliberately NOT the
  // main cameraBuffer_ above (shadow_cast.slang never reads the
  // camera/lighting fields cameraBuffer_ otherwise carries).
  auto shadowLightSpaceBufferResult = device_->createBuffer(
      {.purpose = BufferPurpose::Uniform, .sizeBytes = 128, .debugName = ATL_DEBUG_NAME("shadow_light_space_uniform")});
  if (shadowLightSpaceBufferResult.isErr()) {
    ATLANTIS_LOG_ERROR("createBuffer() (shadow light-space uniform) failed");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(
        RuntimeInitError::ShadowLightSpaceBufferCreateFailed);
  }
  shadowLightSpaceBuffer_ = std::move(shadowLightSpaceBufferResult.value());

  // No hdrColorTarget_/outputTransform*Pipeline_ construction step
  // here -- Plan 0013 Section D6/Spec 0013's own Bootstrap Sequencing
  // Detail: no real swapchain format (or, for hdrColorTarget_, real
  // extent) is known before the first SurfaceCreated, so their own
  // first construction happens inside runFrame()'s own resize-/format-
  // change checks below -- exactly the code path that later handles
  // every subsequent resize/format change identically.

  // Step 5: scene load -- Plan 0015 Section D10, steps (a)-(g), factored
  // into loadAndInstantiateScene() (scene_load.h) so V20's own manifest/
  // artifact/dependency-unresolved failure paths are directly testable
  // without a real Device (see that header's own comment). Replaces the
  // former fixed, hardcoded six-entity validation scene (Plan 0014
  // Section D9) and its own single-asset load/Mesh-create steps: mesh
  // resolution and loading are now driven entirely by the scene's own
  // declared Renderable references and dependency manifest, not a
  // single hardcoded AssetId. Every early-return happens before scene_/
  // meshResourceMap_ are ever touched -- both remain in their own
  // default, harmless states (std::nullopt / empty) on any failure
  // path, so RuntimeApplication never reaches Running with a partially-
  // published scene.
  auto sceneLoadResult = loadAndBakeScene(config, device_.get(), vertexInputLayout_,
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
  planarResources_ = {};
  worldAccess_.emplace(std::move(access));  // Plan 0052 P9: the client boundary over scene_
  meshResourceMap_ = std::move(outcome.meshResourceMap);
  materialDataMap_ = std::move(outcome.materialDataMap);
  textureDataMap_ = std::move(outcome.textureDataMap);
  pickGeometry_ = std::move(outcome.pickGeometry);  // Plan 0062 P5
  pickGeometryRetained_ = config.retainPickGeometry;
  hostedPlaytest_ = config.parentWindow.has_value();
  viewportVisibilityEnabled_ = config.parentWindow.has_value() && pickGeometryRetained_;  // Spec 0064 / ADR-0128 D2
  sceneGuid_ = outcome.sceneGuid;
  assetCatalogPath_ = config.assetCatalogPath;  // Plan 0065 P4: a reload resolves through it
  environmentData_ = std::move(loadedEnvironment);

  // Plan 0044 P9 (ruling O2): a scene whose active camera turns bloom on
  // needs the bloom Pipelines; without them, fail by name rather than
  // silently rendering the scene without its bloom.
  if (const auto activeCamera = collectActiveCamera(*scene_); activeCamera.has_value()) {
    sceneWantsBloom_ = activeCamera->camera.bloom.strength > 0.0f;
  }
  if (sceneWantsBloom_ && !bloomPipelines_[0]) {
    ATLANTIS_LOG_ERROR("The scene's camera turns bloom on, but no bloom shader paths are configured");
    lifecycle_.markFailed();
    return atlantis::Result<std::monostate, RuntimeInitError>::Err(RuntimeInitError::BloomConfigInvalid);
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
  // Spec 0064 / ADR-0126 D1: child-window mode under the given parent.
  if (config.parentWindow.has_value()) {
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

void RuntimeApplication::performPendingSceneReload() {
  ATL_PROFILE_SCOPE("SceneReload");
  const atlantis::asset_system::ValidatedSceneData scene = std::move(*pendingSceneReload_);
  pendingSceneReload_.reset();
  const auto applyId = std::exchange(pendingReloadId_, std::nullopt);
  namespace ac = connection::authoring;
  const auto failed = [&](ac::ReloadError error, std::string_view detail,
                          std::optional<ac::SceneEnvironmentApplyDetail> environmentDetail = {}) {
    if (applyId) {
      reloadResult_.emplace(*applyId, Result<std::uint64_t, ac::ReloadError>::Err(error), environmentDetail);
      ATLANTIS_LOG_ERROR("apply {} failed ({}): {}", connection::authoring::toString(*applyId),
                         connection::authoring::toString(error), detail);
    } else {
      ATLANTIS_LOG_ERROR("scene reload failed: {}", detail);
    }
  };

  const auto selected = scene.environment();
  auto environment = selected && sceneEnvironmentCatalog_ ? selectSceneEnvironment(*sceneEnvironmentCatalog_, *selected)
                                                           : startupEnvironment_;
  const auto environmentFailed = [&](ac::SceneEnvironmentFailure reason, ac::ReloadError error) {
    const auto guid = selected ? asset_system::toString(*selected) : std::string("Inherit");
    ATLANTIS_LOG_ERROR("scene environment {} Apply: {}", guid, ac::toString(reason));
    failed(error, ac::toString(reason), ac::SceneEnvironmentApplyDetail{{selected}, reason});
  };
  if (selected && (!environment || !environment->asset)) {
    environmentFailed(ac::SceneEnvironmentFailure::Unavailable, ac::ReloadError::ScenePreparationFailed);
    return;
  }
  if (activeEnvironment_.has_value() != environment.has_value()) {
    environmentFailed(ac::SceneEnvironmentFailure::BuildOpenRequired, ac::ReloadError::RenderPreparationFailed);
    return;
  }
  const bool switching = environment != activeEnvironment_;

  // Resolve, load what is missing and bake -- nothing of this application is
  // touched yet, so any failure leaves the current World as it was.
  const LoadedSceneResources loaded{meshResourceMap_, materialDataMap_, textureDataMap_};
  auto loadResult = loadSceneForReload(assetCatalogPath_, scene, loaded, device_.get(), vertexInputLayout_,
                                       pickGeometryRetained_);
  if (loadResult.isErr()) {
    failed(connection::authoring::ReloadError::ScenePreparationFailed, toString(loadResult.error()));
    return;
  }
  SceneReloadOutcome& outcome = loadResult.value();

  // Plan 0044 P9: a scene whose active camera turns bloom on needs the bloom
  // Pipelines, and its targets at the current extent, as a fresh start
  // builds them.
  bool wantsBloom = false;
  if (const auto activeCamera = collectActiveCamera(outcome.scene); activeCamera.has_value()) {
    wantsBloom = activeCamera->camera.bloom.strength > 0.0f;
  }
  if (wantsBloom && !bloomPipelines_[0]) {
    failed(connection::authoring::ReloadError::RenderPreparationFailed,
           "its camera turns bloom on, but no bloom shader paths are configured");
    return;
  }
  std::optional<atlantis::renderer::BloomTargets> newBloomTargets;
  if (wantsBloom && !bloomTargets_.has_value() && lastSeenExtent_.has_value()) {
    auto created = atlantis::renderer::createBloomTargets(*device_, *lastSeenExtent_);
    if (created.isErr()) {
      failed(connection::authoring::ReloadError::RenderPreparationFailed, "createBloomTargets() failed");
      return;
    }
    newBloomTargets.emplace(std::move(created.value()));
  }

  std::optional<EnvironmentLightingResources> newEnvironment;
  if (switching) {
    if (incompleteRenderLook_ || incompleteEnvironmentUpload_) {
      environmentFailed(ac::SceneEnvironmentFailure::PreparationFailed, ac::ReloadError::RuntimeStopped);
      return;
    }
    auto data = loadSceneEnvironment(*environment, assetCatalogPath_);
    if (!data) {
      environmentFailed(ac::SceneEnvironmentFailure::Unavailable, ac::ReloadError::ScenePreparationFailed);
      return;
    }
    auto uploaded = uploadSceneEnvironment(*data);
    if (uploaded.isErr()) {
      environmentFailed(ac::SceneEnvironmentFailure::PreparationFailed, uploaded.error());
      return;
    }
    newEnvironment.emplace(std::move(uploaded.value()));
  }

  auto bakedScene = std::make_unique<atlantis::world::BakedScene>(std::move(outcome.scene));
  atlantis::world::access::RuntimeWorldAccess access(*bakedScene);

  // The GPU finishes every frame that used what is about to be released (the
  // SurfaceDestroyed teardown's pattern).
  if (device_->waitIdle().isErr()) {
    failed(connection::authoring::ReloadError::RuntimeStopped,
           "waitIdle() failed at the scene reload swap -- treated as fatal");
    lifecycle_.markFailed();
    return;
  }

#ifdef ATLANTIS_DEFERRED_FRAME
  if (!restoreDeferredMaterials()) {
    failed(connection::authoring::ReloadError::RuntimeStopped, "cannot restore the Forward material table");
    lifecycle_.markFailed();
    return;
  }
  deferredFallbackDepthBytes_ = std::max(deferredFallbackDepthBytes_, deferredLive_.depthBytes);
  deferredLive_.ao.retire();
  deferredLive_ = {};
  deferredKey_.reset();
  deferredLiveBytes_ = 0;
  depthOfField_ = {};
#endif

  // The swap: the World and its access together, every open connection
  // re-bound to the new access (ADR-0131 D4).
  if (endpoint_.endpoint) endpoint_.endpoint->detach();
  worldAccess_ = std::move(access);
  scene_ = std::move(bakedScene);
  localShadowLight_ = outcome.localShadowLight;
  planarReceiver_ = outcome.planarReceiver;
  planarResources_ = {};
  localShadowUnavailable_ = false;
  localShadowFailureLogged_ = false;
  localShadowReceivers_.clear();
  ambientOcclusion_.retire();
  diffuseGi_ = {};
  diffuseGiDraws_.clear();
  if (!localShadowLight_) {
    localShadowAtlas_.reset();
    localShadowCaster_.reset();
  }
  if (endpoint_.endpoint) endpoint_.endpoint->attach(*worldAccess_);

  // Release what the new scene no longer references, then adopt what it
  // newly loaded: the maps then hold exactly what a fresh start would load.
  const std::unordered_set<atlantis::asset_system::AssetId> meshes(outcome.meshes.begin(), outcome.meshes.end());
  const std::unordered_set<atlantis::asset_system::AssetId> materials(outcome.materials.begin(),
                                                                      outcome.materials.end());
  const std::unordered_set<atlantis::asset_system::AssetId> textures(outcome.textures.begin(), outcome.textures.end());
  const auto unreferenced = [](const auto& kept) {
    return [&kept](const auto& entry) { return !kept.contains(entry.first); };
  };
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

  if (newEnvironment) {
    environmentData_.reset();
    environmentLightingResources_.emplace(std::move(*newEnvironment));
    activeEnvironment_ = std::move(environment);
  }
  sceneWantsBloom_ = wantsBloom;
  if (newBloomTargets.has_value()) {
    bloomTargets_.reset();
    bloomTargets_.emplace(std::move(*newBloomTargets));
  } else if (!wantsBloom) {
    bloomTargets_.reset();  // a fresh start on a scene without bloom builds none
  }
  clearViewportVisibility();
  blackSkyBackground_ = scene.blackSkyBackground();
  ++sceneGeneration_;
  if (applyId) {
    reloadResult_.emplace(*applyId, Result<std::uint64_t, connection::authoring::ReloadError>::Ok(sceneGeneration_));
    ATLANTIS_LOG_INFO("apply {} applied generation {}", connection::authoring::toString(*applyId), sceneGeneration_);
  }
  ATLANTIS_LOG_INFO("scene reload swapped in: generation {}", sceneGeneration_);
}

void RuntimeApplication::logLocalShadowFallback() {
  if (localShadowFailureLogged_) return;
  ATLANTIS_LOG_WARN("Local point shadow unavailable for scene generation {}. Check atlas device support and shader package.",
                    sceneGeneration_);
  localShadowFailureLogged_ = true;
}

std::unique_ptr<rhi::ShadowMap> RuntimeApplication::createLocalShadowAtlas(std::string_view name) {
  auto atlas = device_->createShadowMap({.extent = renderer::kLocalShadowExtent, .debugName = name});
  return atlas.isOk() ? std::move(atlas.value()) : nullptr;
}

bool RuntimeApplication::isPlanarReceiver(const RenderableExtractionInput& input) const {
  return planarReceiver_ && input.entity == planarReceiver_->entity &&
      input.renderable.meshAsset == planarReceiver_->mesh &&
      input.renderable.materialAsset == planarReceiver_->material;
}

std::unique_ptr<rhi::Pipeline> RuntimeApplication::makeSceneVariantPipeline(const renderer::Material& material,
    bool receiver, bool isolated, std::uint32_t& binding, const DiffuseGiMaterialVariant* gi
#ifdef ATLANTIS_DEFERRED_FRAME
    , bool deferred, bool pointReceiver, const std::vector<std::uint32_t>* preparedFragment
#endif
    ) {
  using Kind = asset_system::MaterialKind;
  using Layout = renderer::MaterialPushConstantLayout;
  using Words = std::vector<std::uint32_t>;
  const bool ibl = material.environmentBinding() == renderer::MaterialEnvironmentBinding::Ibl;
  const bool normal = material.normalMapTexture() != nullptr;
  const bool packed = material.metallicRoughnessMap() != nullptr;
  const bool occlusion = material.occlusionMap() != nullptr;
  const Words* vertex = &vertexSpirv_;
  const Words* fragment = &fragmentSpirv_;
  const rhi::VertexInputLayout* layout = &vertexInputLayout_;
  Kind kind = Kind::UnlitTextured;
  std::uint32_t push = 64;
  std::uint32_t count = 0;
  const auto select = [&](Kind selected, const rhi::VertexInputLayout& in, const Words& vs,
                          const Words& fs, std::uint32_t size) {
    kind = selected;
    vertex = &vs;
    fragment = &fs;
    layout = &in;
    push = size;
    count = sampledTextureBindingCountFor(kind, ibl, normal) + (packed ? 1u : 0u) + (occlusion ? 1u : 0u);
  };
  switch (material.pushConstantLayout()) {
    case Layout::ObjectToWorldOnly:
      if (material.isLitTextured()) {
        select(Kind::LitTextured, litTexturedVertexInputLayout_, litTexturedVertexSpirv_, litTexturedFragmentSpirv_, 64);
      } else if (material.sampledTexture()) {
        select(Kind::UnlitTextured, unlitTexturedVertexInputLayout_, unlitTexturedVertexSpirv_,
               unlitTexturedFragmentSpirv_, 64);
      }
      break;
    case Layout::PbrDirectLit:
      if (ibl && normal) {
        select(Kind::PbrDirectLit, pbrIblNormalMapVertexInputLayout_, pbrIblNormalMapVertexSpirv_,
               occlusion ? (packed ? occlusionNormalPackedFragmentSpirv_ : occlusionNormalFragmentSpirv_)
                         : pbrIblNormalMapFragmentSpirv_, 112);
      } else if (ibl) {
        select(Kind::PbrDirectLit, pbrIblVertexInputLayout_, pbrIblVertexSpirv_,
               occlusion ? (packed ? occlusionPackedFragmentSpirv_ : occlusionFragmentSpirv_) : pbrIblFragmentSpirv_, 112);
      } else if (normal) {
        select(Kind::PbrDirectLit, pbrDirectLitNormalMapVertexInputLayout_, pbrDirectLitNormalMapVertexSpirv_,
               packed ? packedNormalFragmentSpirv_ : pbrDirectLitNormalMapFragmentSpirv_, 112);
      } else {
        select(Kind::PbrDirectLit, pbrDirectLitVertexInputLayout_, pbrDirectLitVertexSpirv_,
               packed ? packedFragmentSpirv_ : pbrDirectLitFragmentSpirv_, 112);
      }
      break;
    case Layout::PbrClearcoat:
      if (normal) select(Kind::PbrClearcoat, pbrClearcoatIblNormalMapVertexInputLayout_,
                         pbrClearcoatIblNormalMapVertexSpirv_, pbrClearcoatIblNormalMapFragmentSpirv_, 112);
      else select(Kind::PbrClearcoat, pbrClearcoatIblVertexInputLayout_,
                  pbrClearcoatIblVertexSpirv_, pbrClearcoatIblFragmentSpirv_, 112);
      break;
    case Layout::PbrSheen:
      if (normal) select(Kind::PbrSheen, pbrSheenIblNormalMapVertexInputLayout_,
                         pbrSheenIblNormalMapVertexSpirv_, pbrSheenIblNormalMapFragmentSpirv_, 128);
      else select(Kind::PbrSheen, pbrSheenIblVertexInputLayout_, pbrSheenIblVertexSpirv_, pbrSheenIblFragmentSpirv_, 128);
      break;
    case Layout::PbrAnisotropic:
      if (normal) select(Kind::PbrAnisotropic, pbrAnisotropicIblNormalMapVertexInputLayout_,
                         pbrAnisotropicIblNormalMapVertexSpirv_, pbrAnisotropicIblNormalMapFragmentSpirv_, 112);
      else select(Kind::PbrAnisotropic, pbrAnisotropicIblVertexInputLayout_,
                  pbrAnisotropicIblVertexSpirv_, pbrAnisotropicIblFragmentSpirv_, 112);
      break;
  }
  std::optional<Words> receiverVertex;
  std::optional<Words> receiverFragment;
  if (receiver || gi) {
    if (receiver && kind != Kind::PbrDirectLit) return {};
    std::string shader;
    switch (kind) {
      case Kind::UnlitTextured: shader = material.sampledTexture() ? "textured_quad" : "minimal_mesh"; break;
      case Kind::LitTextured: shader = "lit_textured"; break;
      case Kind::PbrDirectLit: shader = ibl ? "pbr_ibl" : "pbr_direct_lit"; break;
      case Kind::PbrClearcoat: shader = "pbr_clearcoat_ibl"; break;
      case Kind::PbrSheen: shader = "pbr_sheen_ibl"; break;
      case Kind::PbrAnisotropic: shader = "pbr_anisotropic_ibl"; break;
    }
    if (normal) shader += "_normal_map";
    if (ibl && occlusion) shader += packed ? "_occlusion_packed" : "_occlusion";
    else if (packed) shader += "_metallic_roughness";
    if (gi) {
      if (gi->omitSpecular) shader.insert(0, "without_specular_");
      if (gi->localShadow) { shader.insert(0, "local_shadow_"); ++count; }
      if (gi->ambientOcclusion) { shader.insert(0, "ao_"); ++count; }
    }
    const auto path = localShadowShaderDirectory_.parent_path() /
        (gi ? "screen_space_diffuse_gi" : "planar_reflection") / ((gi ? "ssgi_" : "planar_") + shader);
    receiverVertex = loadSpirvFile(path.string() + ".vert.spv");
    receiverFragment = loadSpirvFile(path.string() + ".frag.spv");
    if (!receiverVertex || !receiverFragment) {
      if (gi) ATLANTIS_LOG_WARN("Screen-space diffuse GI shader missing: {}", path.string());
      return {};
    }
    vertex = &*receiverVertex;
    fragment = &*receiverFragment;
    if (receiver) binding = ++count;
  }
#ifdef ATLANTIS_DEFERRED_FRAME
  if (deferred) {
    if (kind == Kind::PbrDirectLit) count = 2U + normal + packed + occlusion;
    if (kind == Kind::LitTextured && pointReceiver) ++count;
    if (preparedFragment) {
      fragment = preparedFragment;
    } else {
      const auto shader = deferredMaterialShader(material, pointReceiver);
      receiverFragment = loadSpirvFile((deferredShaderDirectory_ / shader).string());
      if (!receiverFragment) return {};
      fragment = &*receiverFragment;
    }
  }
#endif
  if (vertex->empty() || fragment->empty()) return {};
  auto pipeline = device_->createPipeline({
      .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
      .vertexInputLayout = *layout, .colorFormat = rhi::HdrFormat::Rgba16Float,
      .depthFormat = rhi::DepthFormat::D32Sfloat, .pushConstantSizeBytes = push,
      .sampledTextureBindingCount = count, .depthWriteEnabled = !receiver,
      .colorBlendMode = receiver ? rhi::ColorBlendMode::AlphaBlend : rhi::ColorBlendMode::Disabled,
      .isolatedBindingsOnly = isolated, .hasDiffuseGiAttachments = gi != nullptr,
#ifdef ATLANTIS_DEFERRED_FRAME
      .colorAttachmentLayout = deferred ? rhi::ColorAttachmentLayout::ThreeHdr : rhi::ColorAttachmentLayout::Default,
#endif
      .debugName = ATL_DEBUG_NAME(gi ? "pipeline:ssgi_material" : receiver ? "pipeline:planar_receiver" : "pipeline:planar_producer")});
  if (gi && pipeline.isErr())
    ATLANTIS_LOG_WARN("Screen-space diffuse GI material pipeline creation failed ({})", static_cast<int>(pipeline.error()));
  return pipeline.isOk() ? std::move(pipeline.value()) : nullptr;
}

void RuntimeApplication::reportPlanarPath(std::string_view view, bool deferred, bool active,
    const PlanarResources& resources, std::uint64_t occupied) {
  ATLANTIS_LOG_INFO(
      "Planar path view={} route={} effective={} reason={} color_bytes={} depth_bytes={} mirror_camera_bytes={} "
      "receiver_camera_bytes={} peak_bytes={} released_bytes={}",
      view, deferred ? "deferred" : "forward", active ? "on" : "off", resources.disposition,
      resources.colorBytes, resources.depthBytes, resources.cameraBytes, resources.receiverCameraBytes,
      occupied + resources.preparationPeak, resources.preparationPeak - resources.allocationBytes());
}

std::optional<PlanarView> RuntimeApplication::preparePlanarReflection(PlanarResources& resources,
    std::span<const renderer::DrawItem> items, const CameraMatrices& camera,
    const CameraWorldPositionData& position, rhi::Extent2D extent, bool isolated, bool capture,
    std::optional<std::uint64_t> allocationRoom) {
  if (!planarReceiver_) return {};
  resources.preparationPeak = resources.allocationBytes();
  const auto receiver = std::ranges::find_if(items, [](const auto& item) { return item.planarReceiver; });
  const auto view = receiver != items.end() && !receiver->omitEnvironmentSpecular
      ? makePlanarView(planarReceiver_->surface, receiver->objectToWorld, camera, position, extent.width, extent.height)
      : std::nullopt;
  if (!view) {
    const auto releasedBytes = resources.allocationBytes();
    resources = {};
    resources.preparationPeak = releasedBytes;
    resources.disposition = receiver == items.end() ? "receiver-ineligible" : "aperture-ineligible";
    return {};
  }

  const rhi::Extent2D target{view->extent[0], view->extent[1]};
  const auto room = allocationRoom ? std::min(*allocationRoom, kPlanarContextBudget) : UINT64_MAX;
  if (allocationRoom && resources.refusedExtent == target && resources.refusedRoom == room &&
      resources.receiverMaterial == receiver->material)
    return {};
  const auto decline = [&](std::string_view reason) -> std::optional<PlanarView> {
    const auto peak = resources.preparationPeak;
    resources = {};
    resources.disposition = reason;
    resources.preparationPeak = peak;
    resources.refusedExtent = target;
    resources.refusedRoom = room;
    resources.receiverMaterial = receiver->material;
    return {};
  };
  if (!resources.receiverPipeline || resources.receiverMaterial != receiver->material) {
    resources.receiverPipeline = makeSceneVariantPipeline(*receiver->material, true, isolated, resources.binding);
    if (!resources.receiverPipeline) return decline("variant-receiver");
    resources.receiverMaterial = receiver->material;
  }

  // The caller has settled uses of the old aperture. Keep its uniform and
  // pipeline owners on a resize, and retire its images before allocating new ones.
  const bool replaceImages = !resources.color || resources.color->extent() != target;
  if (replaceImages) {
    resources.color.reset();
    resources.depth.reset();
    resources.colorBytes = resources.depthBytes = 0;
  }
  const auto retained = resources.allocationBytes();
  if (allocationRoom && retained > room) return decline("budget");
  rhi::AllocationLimit limit{room - retained};
  const auto charge = [&](std::uint64_t& bytes) {
    bytes = limit.committedBytes;
    limit.maxBytes -= bytes;
    resources.preparationPeak = std::max(resources.preparationPeak, resources.allocationBytes());
  };
  const auto name = isolated || capture ? "planar:capture" : "planar:viewport";
  if (replaceImages) {
    auto color = device_->createHdrColorTarget({.extent = target, .debugName = name, .allocation = &limit});
    if (color.isErr())
      return decline(color.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "budget-color" : "allocation-color");
    charge(resources.colorBytes);
    auto depth = device_->createTexture({.extent = target, .debugName = name, .allocation = &limit});
    if (depth.isErr())
      return decline(depth.error() == rhi::TextureCreateError::BudgetExceeded ? "budget-depth" : "allocation-depth");
    charge(resources.depthBytes);
    resources.color = std::move(color.value());
    resources.depth = std::move(depth.value());
  }
  if (!resources.receiverCamera) {
    auto reflected = device_->createBuffer({.purpose = rhi::BufferPurpose::Uniform,
        .sizeBytes = kCameraUniformBufferSizeBytes, .debugName = ATL_DEBUG_NAME("planar_mirror_camera"),
        .allocation = &limit});
    if (reflected.isErr())
      return decline(reflected.error() == rhi::BufferCreateError::BudgetExceeded ? "budget-mirror-camera" : "allocation-mirror-camera");
    charge(resources.cameraBytes);
    auto receiverBuffer = device_->createBuffer({.purpose = rhi::BufferPurpose::Uniform,
        .sizeBytes = kCameraUniformBufferSizeBytes + sizeof(view->screenToUv),
        .debugName = ATL_DEBUG_NAME("planar_receiver_camera"), .allocation = &limit});
    if (receiverBuffer.isErr())
      return decline(receiverBuffer.error() == rhi::BufferCreateError::BudgetExceeded ? "budget-receiver-camera" : "allocation-receiver-camera");
    charge(resources.receiverCameraBytes);
    auto sampler = device_->createSampler({.filter = rhi::Filter::Linear});
    if (sampler.isErr()) return decline("allocation-sampler");
    resources.reflectedCamera = std::move(reflected.value());
    resources.receiverCamera = std::move(receiverBuffer.value());
    resources.sampler = std::move(sampler.value());
  }
  resources.reflectedItems.clear();
  for (const auto& item : items) {
    if (item.material->alphaMode() == renderer::MaterialAlphaMode::Blend) continue;
    if (const auto& bounds = item.mesh->localBounds();
        bounds && !overlapsPlanarFrustum(view->worldToClip, item.objectToWorld, bounds->minimum, bounds->maximum)) continue;
    auto& pipeline = resources.producerPipelines[item.material];
    if (!pipeline) {
      std::uint32_t unused = 0;
      pipeline = makeSceneVariantPipeline(*item.material, false, isolated, unused);
      if (!pipeline) return decline("variant-producer");
    }
    auto& reflected = resources.reflectedItems.emplace_back(item);
    reflected.planarProducerPipeline = pipeline.get();
  }
  resources.refusedExtent = {};
  resources.disposition = "active";
  return view;
}

renderer::PlanarReflectionInput RuntimeApplication::writePlanarReflection(
    PlanarResources& resources, const PlanarView& view, rhi::Buffer& mainCamera) {
  auto* reflected = static_cast<std::byte*>(resources.reflectedCamera->mappedData());
  auto* receiver = static_cast<std::byte*>(resources.receiverCamera->mappedData());
  std::memcpy(reflected, mainCamera.mappedData(), kCameraUniformBufferSizeBytes);
  std::memcpy(receiver, mainCamera.mappedData(), kCameraUniformBufferSizeBytes);
  std::memcpy(receiver + kCameraUniformBufferSizeBytes, view.screenToUv.data(), sizeof(view.screenToUv));
  std::memcpy(reflected, &view.camera, sizeof(view.camera));
  std::memcpy(reflected + kCameraUniformWorldPositionOffsetBytes, &view.position, sizeof(view.position));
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
  return {*resources.color, *resources.depth, *resources.reflectedCamera, *resources.receiverCamera,
          *resources.receiverPipeline, *resources.sampler, resources.binding, resources.reflectedItems};
}

std::optional<renderer::LocalShadowInput> RuntimeApplication::localShadowInput(
    const FrameLightingData& lighting, rhi::ShadowMap* atlas, std::span<const DrawItem> casters) const {
  if (!atlas || !localShadowCaster_ || !lighting.localShadowPointSlot) return {};
  const auto& point = lighting.pointLights[lighting.localShadowPointSlot - 1];
  return renderer::LocalShadowInput{*atlas, *shadowMapSampler_, *localShadowCaster_,
                                   {point.position[0], point.position[1], point.position[2]}, point.range, casters};
}

bool RuntimeApplication::prepareLocalShadowPipelines(std::span<DrawItem> items, const FrameLightingData& lighting,
                                                       LocalShadowReceivers* isolatedReceivers, bool isolatedCapture) {
  if (!localShadowCaster_) {
    const auto vertex = loadSpirvFile((localShadowShaderDirectory_ / "local_shadow_cast.vert.spv").string());
    const auto fragment = loadSpirvFile((localShadowShaderDirectory_ / "local_shadow_cast.frag.spv").string());
    if (!vertex || !fragment) return false;
    auto pipeline = device_->createPipeline({
        .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
        .vertexInputLayout = meshPositionVertexLayout_, .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = sizeof(Mat4), .hasCameraUniformBinding = false,
        .hasDepthAttachment = true, .depthWriteEnabled = true, .hasColorAttachment = false,
        .debugName = ATL_DEBUG_NAME("pipeline:local_shadow_cast")});
    if (pipeline.isErr()) return false;
    localShadowCaster_ = std::move(pipeline.value());
  }

  const auto& light = lighting.pointLights[lighting.localShadowPointSlot - 1];
  const std::array position{light.position[0], light.position[1], light.position[2]};
  const auto cacheFor = [&](const DrawItem& item) -> LocalShadowReceivers& {
    return (item.omitEnvironmentSpecular || isolatedCapture) && isolatedReceivers ? *isolatedReceivers : localShadowReceivers_;
  };
  for (const DrawItem& item : items) {
    const auto& material = *item.material;
    const bool lit = material.isLitTextured();
    if (!lit && material.pushConstantLayout() != renderer::MaterialPushConstantLayout::PbrDirectLit) continue;
    if (!renderer::intersectsPointLightRange(item, position, light.range)) continue;
    // Materials with distinct textures need distinct viewport descriptor sets.
    // A capture-only material's set and lifetime belong to its scratch map.
    auto& cache = cacheFor(item);
    if (cache.contains(&material)) continue;
    const bool ibl = material.environmentBinding() == renderer::MaterialEnvironmentBinding::Ibl;
    const bool normal = material.normalMapTexture() != nullptr;
    const bool packed = material.metallicRoughnessMap() != nullptr;
    const bool occlusion = material.occlusionMap() != nullptr;
    const bool blend = material.alphaMode() == renderer::MaterialAlphaMode::Blend;
    std::string shader = lit ? "lit_textured" : (ibl ? "pbr_ibl" : "pbr_direct_lit");
    if (normal) shader += "_normal_map";
    if (ibl && occlusion) shader += packed ? "_occlusion_packed" : "_occlusion";
    else if (packed) shader += "_metallic_roughness";
    if (item.omitEnvironmentSpecular) shader.insert(0, "without_specular_");
    const auto kind = lit ? asset_system::MaterialKind::LitTextured : asset_system::MaterialKind::PbrDirectLit;
    const auto atlasBinding = sampledTextureBindingCountFor(kind, ibl, normal) + (packed ? 1u : 0u) +
                              (occlusion ? 1u : 0u) + 1u;
    {
      const auto base = localShadowShaderDirectory_ / ("local_shadow_" + shader);
      const auto vertex = loadSpirvFile(base.string() + ".vert.spv");
      const auto fragment = loadSpirvFile(base.string() + ".frag.spv");
      if (!vertex || !fragment) {
        ATLANTIS_LOG_WARN("Local shadow receiver shader missing: {}", base.string());
        return false;
      }
      const auto& layout = lit ? litTexturedVertexInputLayout_
          : (normal ? (ibl ? pbrIblNormalMapVertexInputLayout_ : pbrDirectLitNormalMapVertexInputLayout_)
                    : (ibl ? pbrIblVertexInputLayout_ : pbrDirectLitVertexInputLayout_));
      auto pipeline = device_->createPipeline({
          .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
          .vertexInputLayout = layout, .colorFormat = rhi::HdrFormat::Rgba16Float,
          .depthFormat = rhi::DepthFormat::D32Sfloat, .pushConstantSizeBytes = lit ? 64u : 112u,
          .sampledTextureBindingCount = atlasBinding, .depthWriteEnabled = !blend,
          .colorBlendMode = blend ? rhi::ColorBlendMode::AlphaBlend : rhi::ColorBlendMode::Disabled,
          .isolatedBindingsOnly = &cache == isolatedReceivers,
          .debugName = ATL_DEBUG_NAME("pipeline:local_shadow:" + shader)});
      if (pipeline.isErr()) {
        ATLANTIS_LOG_WARN("Local shadow receiver pipeline {} failed ({})", shader, static_cast<int>(pipeline.error()));
        return false;
      }
      cache.emplace(&material, LocalShadowReceiver{std::move(pipeline.value()), atlasBinding});
    }
  }
  // Use one pipeline for all occurrences of a material in the frame. The
  // shader already rejects fragments outside range. Using both variants for
  // the same material would also spend two sets in an isolated capture.
  for (DrawItem& item : items) {
    const auto& cache = cacheFor(item);
    if (const auto found = cache.find(item.material); found != cache.end()) {
      item.localShadowPipeline = found->second.pipeline.get();
      item.localShadowBinding = found->second.binding;
    }
  }
  return true;
}

namespace {
std::uint64_t temporalContent(std::span<const renderer::DrawItem> draws, const FrameLightingData& lights,
                              float shadowOffset, float shadowWidth, const FogData& fog) {
  std::uint64_t digest = 14695981039346656037ULL;
  const auto mix = [&](std::uint64_t value) { digest = (digest ^ value) * 1099511628211ULL; };
  for (const auto& draw : draws) {
    mix(reinterpret_cast<std::uintptr_t>(draw.mesh));
    mix(reinterpret_cast<std::uintptr_t>(draw.material));
    for (const float value : draw.objectToWorld) mix(std::bit_cast<std::uint32_t>(value));
  }
  for (const auto byte : std::as_bytes(std::span(&lights, 1))) mix(std::to_integer<unsigned>(byte));
  for (const auto byte : std::as_bytes(std::span(&fog, 1))) mix(std::to_integer<unsigned>(byte));
  mix(std::bit_cast<std::uint32_t>(shadowOffset));
  mix(std::bit_cast<std::uint32_t>(shadowWidth));
  return digest;
}
} // namespace

std::unique_ptr<rhi::Pipeline> RuntimeApplication::createFullscreenHdrPipeline(
    const std::filesystem::path& base, [[maybe_unused]] std::string_view name, std::uint32_t textureCount,
    std::uint32_t pushBytes, bool depthAttachment) {
  const auto vertex = loadSpirvFile(base.string() + ".vert.spv");
  const auto fragment = loadSpirvFile(base.string() + ".frag.spv");
  if (!vertex || !fragment) return {};
  auto result = device_->createPipeline({
      .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
      .vertexInputLayout = {sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}},
      .colorFormat = rhi::HdrFormat::Rgba16Float, .pushConstantSizeBytes = pushBytes,
      .sampledTextureBindingCount = textureCount, .hasCameraUniformBinding = false,
      .hasDepthAttachment = depthAttachment, .depthWriteEnabled = false, .depthTestEnabled = false,
      .debugName = ATL_DEBUG_NAME(name)});
  return result.isOk() ? std::move(result.value()) : nullptr;
}

std::optional<renderer::DepthOfFieldInput> RuntimeApplication::prepareDepthOfField(
    DepthOfFieldResources& resources, std::unique_ptr<rhi::Texture>& depth, rhi::Extent2D extent,
    const world::CameraDepthOfField& lens, const CameraMatrices& camera,
    std::span<const renderer::DrawItem> items, bool existingBlendTarget, bool retainPreparedTargets,
    rhi::AllocationLimit* allocation) {
  if (resources.extent != extent) {
    resources = {};
    resources.extent = extent;
  }
  if (resources.unavailable) return std::nullopt;
  const auto fallback = [&](std::string_view refusal) -> std::optional<renderer::DepthOfFieldInput> {
    // Independent capture preflights several serial submissions. Earlier
    // views may already borrow these targets even if a later one is refused.
    if (!retainPreparedTargets) {
      resources = {};
      resources.extent = extent;
    }
    resources.unavailable = true;
    resources.refusal = refusal;
    ATLANTIS_LOG_WARN("Depth of field unavailable for {}x{}: {}", extent.width, extent.height, refusal);
    return std::nullopt;
  };
  const auto charge = [&] {
    if (!allocation) return std::uint64_t{0};
    allocation->maxBytes -= allocation->committedBytes;
    return allocation->committedBytes;
  };
  const auto parent = localShadowShaderDirectory_.parent_path();
  if (!depthOfFieldGather_) {
    depthOfFieldGather_ = createFullscreenHdrPipeline(parent / "depth_of_field/depth_of_field",
        "depth_of_field", 2, sizeof(renderer::DepthOfFieldConstants), false);
    if (!depthOfFieldGather_) return fallback("dof-pipeline");
  }
  const bool needsBlendTarget = !existingBlendTarget && std::ranges::any_of(items, [](const auto& item) {
    return item.material->alphaMode() == renderer::MaterialAlphaMode::Blend;
  });
  if (needsBlendTarget && !temporalComposite_) {
    temporalComposite_ = createFullscreenHdrPipeline(parent / "temporal_antialiasing/taa_composite",
                                                      "taa_composite", 1, 0, true);
    if (!temporalComposite_) return fallback("dof-copy-pipeline");
  }
  if (!resources.color) {
    auto result = device_->createHdrColorTarget({.extent = extent, .debugName = ATL_DEBUG_NAME("dof_hdr"),
                                                .allocation = allocation});
    if (result.isErr())
      return fallback(result.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "dof-budget" : "dof-hdr");
    resources.colorBytes = charge();
    resources.color = std::move(result.value());
  }
  if (!needsBlendTarget) {
    if (!retainPreparedTargets) {
      resources.continuation.reset();
      resources.continuationBytes = 0;
    }
  } else if (!resources.continuation) {
    auto result = device_->createHdrColorTarget({.extent = extent, .debugName = ATL_DEBUG_NAME("dof_composition"),
                                                .allocation = allocation});
    if (result.isErr())
      return fallback(result.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "dof-budget" : "dof-composition");
    resources.continuationBytes = charge();
    resources.continuation = std::move(result.value());
  }
  if (!depth || !depth->isSampleable()) {
    auto sampled = device_->createTexture({.extent = extent, .sampled = true, .debugName = ATL_DEBUG_NAME("dof_depth"),
                                           .allocation = allocation});
    if (sampled.isErr())
      return fallback(sampled.error() == rhi::TextureCreateError::BudgetExceeded ? "dof-budget" : "dof-depth");
    resources.depthBytes = charge();
    depth = std::move(sampled.value());
  }
  return renderer::DepthOfFieldInput{*resources.color, *depthOfFieldGather_, *shadowMapSampler_,
      {{1.0f / extent.width, 1.0f / extent.height}, {camera.projection[10], camera.projection[14]},
       1.0f / lens.focusDistance, 1.0f / lens.farTransition, lens.farBlurRadius},
      needsBlendTarget ? resources.continuation.get() : nullptr,
      needsBlendTarget ? temporalComposite_.get() : nullptr};
}

bool RuntimeApplication::prepareTemporalResources(TemporalResources& resources,
    std::unique_ptr<rhi::Texture>& depth, rhi::Extent2D extent, bool blend, rhi::AllocationLimit* allocation) {
  if (!(resources.extent == extent)) {
    resources = {};
    resources.extent = extent;
  }
  if (resources.unavailable) return false;
  const auto fallback = [&](std::string_view refusal) {
    resources = {};
    resources.extent = extent;
    resources.unavailable = true;
    resources.refusal = refusal;
    ATLANTIS_LOG_WARN("Temporal antialiasing unavailable for {}x{}: {}", extent.width, extent.height, refusal);
    return false;
  };
  const auto charge = [&] {
    if (!allocation) return std::uint64_t{0};
    allocation->maxBytes -= allocation->committedBytes;
    return allocation->committedBytes;
  };
  if (!temporalResolve_) {
    const auto directory = localShadowShaderDirectory_.parent_path() / "temporal_antialiasing";
    auto resolve = createFullscreenHdrPipeline(directory / "taa_resolve", "taa_resolve", 3,
                                                sizeof(renderer::TemporalResolveConstants), false);
    auto linear = device_->createSampler({.filter = rhi::Filter::Linear, .debugName = ATL_DEBUG_NAME("taa_linear")});
    if (!resolve || linear.isErr()) return fallback("taa-pipeline");
    if (!temporalComposite_) {
      temporalComposite_ = createFullscreenHdrPipeline(directory / "taa_composite", "taa_composite", 1, 0, true);
      if (!temporalComposite_) return fallback("taa-pipeline");
    }
    temporalResolve_ = std::move(resolve);
    temporalLinear_ = std::move(linear.value());
  }
  if (!resources.history[0]) {
    const std::array names{ATL_DEBUG_NAME("taa_history_0"), ATL_DEBUG_NAME("taa_history_1")};
    for (std::size_t index = 0; index < names.size(); ++index) {
      auto image = device_->createHdrColorTarget({.extent = extent, .debugName = names[index], .allocation = allocation});
      if (image.isErr())
        return fallback(image.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "taa-budget" : "taa-history");
      resources.historyBytes += charge();
      resources.history[index] = std::move(image.value());
    }
  }
  if (blend && !resources.composition) {
    auto composed = device_->createHdrColorTarget({.extent = extent, .debugName = ATL_DEBUG_NAME("taa_composition"),
                                                 .allocation = allocation});
    if (composed.isErr())
      return fallback(composed.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "taa-budget" : "taa-composition");
    resources.compositionBytes = charge();
    resources.composition = std::move(composed.value());
  } else if (!blend) {
    resources.composition.reset();
    resources.compositionBytes = 0;
  }
  if (!depth || !depth->isSampleable()) {
    auto sampled = device_->createTexture({.extent = extent, .sampled = true, .debugName = ATL_DEBUG_NAME("taa_depth"),
                                          .allocation = allocation});
    if (sampled.isErr())
      return fallback(sampled.error() == rhi::TextureCreateError::BudgetExceeded ? "taa-budget" : "taa-depth");
    resources.depthBytes = charge();
    depth = std::move(sampled.value());
  }
  return true;
}

renderer::TemporalAntialiasingInput RuntimeApplication::temporalInput(TemporalResources& resources,
    const CameraMatrices& camera, const CameraWorldPositionData& position) const {
  const auto& p = camera.projection;
  const auto index = resources.next;
  return {resources.valid ? resources.history[1 - index].get() : nullptr,
          *resources.history[index], resources.composition.get(), *temporalResolve_, *temporalComposite_,
          *shadowMapSampler_, *temporalLinear_,
          resources.initialized[index] ? rhi::ResourceState::ShaderRead : rhi::ResourceState::Undefined,
          {detail::previousClipFromView(resources.previousClip, camera.view, position),
           {1.0f / p[0], 1.0f / p[5], p[10], p[14]}, {p[8], p[9]},
           {1.0f / resources.extent.width, 1.0f / resources.extent.height}, resources.valid ? 1U : 0U}};
}

renderer::ScreenSpaceDiffuseGiConstants RuntimeApplication::diffuseGiConstants(
    const CameraMatrices& camera, rhi::Extent2D extent) {
  const auto& p = camera.projection;
  return {{{1.0f / p[0], 1.0f / p[5], p[10], p[14]}, {extent.width, extent.height}, {p[8], p[9]}},
          {-camera.view[4], -camera.view[5], -camera.view[6], 0.0f}};
}

std::optional<renderer::ScreenSpaceDiffuseGiInput> RuntimeApplication::prepareDiffuseGi(
    DiffuseGiResources& resources, std::vector<rhi::Pipeline*>& draws, std::unique_ptr<rhi::Texture>& depth,
    std::span<const DrawItem> items, const CameraMatrices& camera, rhi::Extent2D extent,
    const renderer::AmbientOcclusionInput* ao, bool localShadow, bool temporal, bool isolated,
    rhi::AllocationLimit* allocation) {
  // The acquired window or the capture's idle preflight has retired work using the previous extent.
  if (resources.extent != extent) {
    resources = {};
    resources.extent = extent;
  }
  if (resources.unavailable) return {};
  const auto fallback = [&](std::string_view reason) -> std::optional<renderer::ScreenSpaceDiffuseGiInput> {
    resources = {};
    resources.extent = extent;
    resources.unavailable = true;
    draws.clear();
    resources.refusal = reason;
    ATLANTIS_LOG_WARN("Screen-space diffuse GI unavailable for {}x{} ({}); using existing lighting",
                      extent.width, extent.height, reason);
    return {};
  };
  const auto dir = localShadowShaderDirectory_.parent_path() / "screen_space_diffuse_gi";
  const auto shader = [&](std::string_view name, rhi::VertexInputLayout layout, std::uint32_t textures,
                          std::uint32_t push, bool depthAttachment, bool sky) -> std::unique_ptr<rhi::Pipeline> {
    const auto base = dir / name;
    const auto vertex = loadSpirvFile(base.string() + ".vert.spv");
    const auto fragment = loadSpirvFile(base.string() + ".frag.spv");
    if (!vertex || !fragment) return {};
    auto pipeline = device_->createPipeline({
        .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
        .vertexInputLayout = std::move(layout), .colorFormat = rhi::HdrFormat::Rgba16Float,
        .pushConstantSizeBytes = push, .sampledTextureBindingCount = textures, .hasCameraUniformBinding = sky,
        .hasDepthAttachment = depthAttachment, .depthWriteEnabled = false, .depthTestEnabled = sky,
        .hasDiffuseGiAttachments = sky, .debugName = ATL_DEBUG_NAME(name)});
    return pipeline.isOk() ? std::move(pipeline.value()) : nullptr;
  };
  bool blend = false;
  const auto materialVariant = [&](std::size_t i) -> DiffuseGiMaterialVariant {
    const auto& item = items[i];
    return {localShadow && item.localShadowPipeline, ao && ao->receivers[i].pipeline, item.omitEnvironmentSpecular};
  };
  const auto variantIndex = [](const DiffuseGiMaterialVariant& variant) {
    return (variant.localShadow ? 1U : 0U) + (variant.ambientOcclusion ? 2U : 0U) + (variant.omitSpecular ? 4U : 0U);
  };
  // Keep the optional draw inside the existing descriptor budget. Unknown and
  // intersecting bounds remain visible. Expand the clip just past the TAA jitter.
  auto conservativeCamera = camera;
  conservativeCamera.projection[0] *= extent.width / (extent.width + 2.0f);
  conservativeCamera.projection[5] *= extent.height / (extent.height + 2.0f);
  const auto clip = cameraViewProjection(conservativeCamera);
  draws.assign(items.size(), nullptr);
  for (auto& [material, variants] : resources.materialPipelines) variants.used = 0;
  for (std::size_t i = 0; i < items.size(); ++i) {
    const auto& item = items[i];
    if (item.material->alphaMode() == renderer::MaterialAlphaMode::Blend) {
      blend = true;
      continue;
    }
    const auto& bounds = item.mesh->localBounds();
    if (bounds && !overlapsPlanarFrustum(clip, item.objectToWorld, bounds->minimum, bounds->maximum)) continue;
    resources.materialPipelines[item.material].used |= 1U << variantIndex(materialVariant(i));
  }
  std::erase_if(resources.materialPipelines, [](const auto& entry) { return entry.second.used == 0; });
  for (auto& [material, variants] : resources.materialPipelines) {
    for (std::size_t key = 0; key < variants.pipelines.size(); ++key) {
      if (!(variants.used & (1U << key))) variants.pipelines[key].reset();
    }
  }
  for (std::size_t i = 0; i < items.size(); ++i) {
    const auto& item = items[i];
    if (item.material->alphaMode() == renderer::MaterialAlphaMode::Blend) continue;
    const auto& bounds = item.mesh->localBounds();
    if (bounds && !overlapsPlanarFrustum(clip, item.objectToWorld, bounds->minimum, bounds->maximum)) continue;
    const auto variant = materialVariant(i);
    auto& pipeline = resources.materialPipelines[item.material].pipelines[variantIndex(variant)];
    if (!pipeline) {
      std::uint32_t unused = 0;
      pipeline = makeSceneVariantPipeline(*item.material, false, isolated, unused, &variant);
      if (!pipeline) return fallback("material pipeline");
    }
    draws[i] = pipeline.get();
  }
  const bool compositionHasDepth = !temporal && blend;
  auto& composition = diffuseGiComposition_[compositionHasDepth ? 1 : 0];
  const auto triangle = rhi::VertexInputLayout{sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}};
  if (!diffuseGiTrace_)
    diffuseGiTrace_ = shader("ssgi_trace", triangle, 3, sizeof(renderer::ScreenSpaceDiffuseGiConstants), false, false);
  if (!composition)
    composition = shader("ssgi_compose", triangle, 4, sizeof(renderer::ScreenSpaceDiffuseGiConstants), compositionHasDepth, false);
  if (skyPipeline_ && !diffuseGiSky_) diffuseGiSky_ = shader("ssgi_sky", skyVertexInputLayout_, 1, 0, true, true);
  if (!diffuseGiTrace_ || !composition || (skyPipeline_ && !diffuseGiSky_)) return fallback("fullscreen pipeline");
  if (!resources.images[0]) {
    constexpr std::array<std::string_view, 4> names{
        "ssgi_diffuse_response", "ssgi_diffuse_fallback", "ssgi_half_radiance", "ssgi_composition"};
    for (std::size_t i = 0; i < names.size(); ++i) {
      const rhi::Extent2D size = i == 2 ? rhi::Extent2D{(extent.width + 1) / 2, (extent.height + 1) / 2} : extent;
      auto image = device_->createHdrColorTarget({.extent = size, .debugName = ATL_DEBUG_NAME(names[i]),
                                                  .allocation = allocation});
      if (image.isErr())
        return fallback(image.error() == rhi::HdrColorTargetCreateError::BudgetExceeded ? "ssgi-budget" : names[i]);
      if (allocation) {
        resources.imageBytes += allocation->committedBytes;
        allocation->maxBytes -= allocation->committedBytes;
      }
      resources.images[i] = std::move(image.value());
    }
  }
  if (!depth || !depth->isSampleable()) {
    auto created = device_->createTexture({.extent = extent, .sampled = true,
        .debugName = ATL_DEBUG_NAME("ssgi_depth"), .allocation = allocation});
    if (created.isErr())
      return fallback(created.error() == rhi::TextureCreateError::BudgetExceeded ? "ssgi-budget" : "sampled depth");
    if (allocation) {
      resources.depthBytes = allocation->committedBytes;
      allocation->maxBytes -= allocation->committedBytes;
    }
    depth = std::move(created.value());
  }
  return renderer::ScreenSpaceDiffuseGiInput{*resources.images[0], *resources.images[1], *resources.images[2],
      *resources.images[3], *diffuseGiTrace_, *composition, diffuseGiSky_.get(), *shadowMapSampler_, draws,
      diffuseGiConstants(camera, extent), compositionHasDepth};
}

namespace {
bool receivesAmbientOcclusion(const renderer::DrawItem& item, bool localShadow) {
  const auto& material = *item.material;
  if (material.alphaMode() != renderer::MaterialAlphaMode::Opaque ||
      material.environmentBinding() != renderer::MaterialEnvironmentBinding::Ibl ||
      material.pushConstantLayout() != renderer::MaterialPushConstantLayout::PbrDirectLit) return false;
  const bool packed = material.metallicRoughnessMap() != nullptr;
  const bool materialAo = material.occlusionMap() != nullptr;
  if (packed && !materialAo) return false;
  // Forward retains its chosen local shadow when the combined material exceeds its sampler budget.
  return !(localShadow && item.localShadowPipeline && packed && materialAo && material.normalMapTexture());
}

bool mayContributeCameraDepth(const renderer::DrawItem& item, const Mat4& clip) {
  const auto& bounds = item.mesh->localBounds();
  return !bounds || overlapsPlanarFrustum(clip, item.objectToWorld, bounds->minimum, bounds->maximum);
}
}  // namespace

#ifdef ATLANTIS_DEFERRED_FRAME
void RuntimeApplication::classifyDeferredAo(DeferredAoDraws& draws, std::span<const renderer::DrawItem> items,
                                           const CameraMatrices& camera, bool localShadow, rhi::Extent2D jitterExtent) {
  const auto unjitteredClip = cameraViewProjection(camera);
  const auto clip = jitterExtent.isZero() ? unjitteredClip : detail::temporalFrustumClip(unjitteredClip,
      static_cast<float>(jitterExtent.width), static_cast<float>(jitterExtent.height));
  draws.receivers.resize(items.size());
  draws.depthCasters.clear();
  bool anyReceiver = false;
  bool filteredDepth = false;
  for (std::size_t index = 0; index < items.size(); ++index) {
    const auto& item = items[index];
    const auto& material = *item.material;
    const bool receives = receivesAmbientOcclusion(item, localShadow);
    draws.receivers[index] = receives;
    anyReceiver |= receives;
    if (filteredDepth || material.alphaMode() == renderer::MaterialAlphaMode::Blend) continue;
    // Stock opaque PBR writers and the AO prepass use the same clip transform,
    // culling and depth state. Passthrough and Mask require the filtered depth.
    if ((material.alphaMode() != renderer::MaterialAlphaMode::Opaque ||
         material.pushConstantLayout() != renderer::MaterialPushConstantLayout::PbrDirectLit) &&
        mayContributeCameraDepth(item, clip)) filteredDepth = true;
  }
  draws.depthMode = DeferredAoDepth::None;
  if (!anyReceiver) return;
  draws.depthMode = filteredDepth ? DeferredAoDepth::Filtered : DeferredAoDepth::Main;
  if (filteredDepth) {
    for (std::uint32_t index = 0; index < items.size(); ++index) {
      const auto& item = items[index];
      if (item.material->alphaMode() == renderer::MaterialAlphaMode::Opaque && mayContributeCameraDepth(item, clip))
        draws.depthCasters.push_back(index);
    }
  }
}
#endif

std::optional<renderer::AmbientOcclusionInput> RuntimeApplication::prepareAmbientOcclusion(
    AmbientOcclusionResources& resources, AmbientOcclusionDraws& draws,
    std::span<const DrawItem> items, const CameraMatrices& camera, rhi::Extent2D extent,
    bool localShadow, bool isolated, const std::uint64_t* room) {
  // Window acquisition and the independent capture preflight have already retired prior GPU work.
  if (resources.extent.width != extent.width || resources.extent.height != extent.height) {
    resources.halfTarget.reset();
    resources.fullTarget.reset();
    resources.halfImage.reset();
    resources.fullImage.reset();
    resources.depth.reset();
    resources.allocationBytes = 0;
    resources.extent = extent;
    resources.unavailable = false;
  }
  if (resources.unavailable) return {};
  const auto fallback = [&]() -> std::optional<renderer::AmbientOcclusionInput> {
    ATLANTIS_LOG_WARN("Ambient Occlusion unavailable for {}x{}; using the existing forward path",
                      extent.width, extent.height);
    resources.unavailable = true;
    return {};
  };
  const auto directory = localShadowShaderDirectory_.parent_path() / "ambient_occlusion";
  const auto clip = cameraViewProjection(camera);
  draws.receivers.assign(items.size(), {});
  draws.depthCasters.clear();
  draws.depthCasters.reserve(items.size());
  bool anyReceiver = false;
  for (std::uint32_t i = 0; i < items.size(); ++i) {
    const auto& item = items[i];
    const auto& material = *item.material;
    if (material.alphaMode() != renderer::MaterialAlphaMode::Opaque) continue;
    if (mayContributeCameraDepth(item, clip)) draws.depthCasters.push_back(i);
    if (!receivesAmbientOcclusion(item, localShadow)) continue;
    const bool normal = material.normalMapTexture() != nullptr;
    const bool packed = material.metallicRoughnessMap() != nullptr;
    const bool materialAo = material.occlusionMap() != nullptr;
    const bool withShadow = localShadow && item.localShadowPipeline != nullptr;
    auto& cache = resources.pipelines[(withShadow ? 1U : 0U) + (item.omitEnvironmentSpecular ? 2U : 0U)];
    const auto binding = sampledTextureBindingCountFor(asset_system::MaterialKind::PbrDirectLit, true, normal) +
                         (packed ? 1U : 0U) + (materialAo ? 1U : 0U) + (withShadow ? 1U : 0U) + 1U;
    auto found = cache.find(&material);
    if (found == cache.end()) {
      std::string shader = withShadow ? "ao_local_shadow_" : "ao_";
      if (item.omitEnvironmentSpecular) shader += "without_specular_";
      shader += normal ? "pbr_ibl_normal_map" : "pbr_ibl";
      if (materialAo) shader += packed ? "_occlusion_packed" : "_occlusion";
      const auto path = directory / shader;
      const auto vertex = loadSpirvFile(path.string() + ".vert.spv");
      const auto fragment = loadSpirvFile(path.string() + ".frag.spv");
      if (!vertex || !fragment) return fallback();
      auto pipeline = device_->createPipeline({
          .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
          .vertexInputLayout = normal ? pbrIblNormalMapVertexInputLayout_ : pbrIblVertexInputLayout_,
          .colorFormat = rhi::HdrFormat::Rgba16Float, .depthFormat = rhi::DepthFormat::D32Sfloat,
          .pushConstantSizeBytes = 112, .sampledTextureBindingCount = binding, .isolatedBindingsOnly = isolated,
          .debugName = ATL_DEBUG_NAME("pipeline:" + shader)});
      if (pipeline.isErr()) return fallback();
      found = cache.emplace(&material, std::move(pipeline.value())).first;
    }
    draws.receivers[i] = {found->second.get(), binding};
    anyReceiver = true;
  }
  if (!anyReceiver) return {};
  if (const auto failure = prepareAmbientOcclusionTargets(resources, extent, true, room); !failure.empty()) {
    if (room) ATLANTIS_LOG_INFO("Forward AO targets declined reason={} partial_bytes={}", failure, resources.allocationBytes);
    return fallback();
  }
  return ambientOcclusionInput(resources, camera, extent, draws.receivers, draws.depthCasters);
}

std::string_view RuntimeApplication::prepareAmbientOcclusionTargets(AmbientOcclusionResources& resources,
    rhi::Extent2D extent, bool filteredDepth, const std::uint64_t* room) {
  const auto directory = localShadowShaderDirectory_.parent_path() / "ambient_occlusion";
  if (filteredDepth && !ambientOcclusionDepthPipeline_) {
    // Separate descriptor set from the directional caster, even though the SPIR-V is identical.
    const auto base = directory.parent_path() / "shadow_cast" / "shadow_cast";
    const auto vertex = loadSpirvFile(base.string() + ".vert.spv");
    const auto fragment = loadSpirvFile(base.string() + ".frag.spv");
    if (!vertex || !fragment) return "ao-variant";
    auto pipeline = device_->createPipeline({
        .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
        .vertexInputLayout = meshPositionVertexLayout_, .depthFormat = rhi::DepthFormat::D32Sfloat,
        .pushConstantSizeBytes = sizeof(Mat4), .hasColorAttachment = false,
        .debugName = ATL_DEBUG_NAME("pipeline:ao_camera_depth")});
    if (pipeline.isErr()) return "ao-variant";
    ambientOcclusionDepthPipeline_ = std::move(pipeline.value());
  }
  if (!ambientOcclusionPipelines_[0]) {
    std::array<std::unique_ptr<rhi::Pipeline>, 2> pipelines;
    constexpr std::array names{"ambient_occlusion", "ambient_occlusion_resolve"};
    for (std::size_t i = 0; i < pipelines.size(); ++i) {
      const auto path = directory / names[i];
      const auto vertex = loadSpirvFile(path.string() + ".vert.spv");
      const auto fragment = loadSpirvFile(path.string() + ".frag.spv");
      if (!vertex || !fragment) return "ao-variant";
      auto pipeline = device_->createPipeline({
          .vertexShader = {vertex->data(), vertex->size()}, .fragmentShader = {fragment->data(), fragment->size()},
          .vertexInputLayout = {sizeof(float) * 2, {{0, 0, rhi::VertexAttributeFormat::Float2}}},
          .colorFormat = rhi::Format::Rgba8Unorm, .pushConstantSizeBytes = sizeof(renderer::AmbientOcclusionConstants),
          .sampledTextureBindingCount = static_cast<std::uint32_t>(i + 1), .hasCameraUniformBinding = false,
          .hasDepthAttachment = false, .debugName = ATL_DEBUG_NAME(names[i])});
      if (pipeline.isErr()) return "ao-variant";
      pipelines[i] = std::move(pipeline.value());
    }
    ambientOcclusionPipelines_ = std::move(pipelines);
  }

  if (resources.halfImage) return {};
  rhi::AllocationLimit limit{room ? *room : 0};
  auto* const allocation = room ? &limit : nullptr;
  const auto charge = [&] {
    if (allocation) {
      resources.allocationBytes += limit.committedBytes;
      limit.maxBytes -= limit.committedBytes;
    }
  };
  std::unique_ptr<rhi::ShadowMap> depth;
  if (filteredDepth) {
    auto created = device_->createShadowMap({.extent = extent, .debugName = ATL_DEBUG_NAME("ao_camera_depth"),
                                            .allocation = allocation});
    if (created.isErr()) return created.error() == rhi::ShadowMapCreateError::BudgetExceeded ? "ao-budget" : "ao-allocation";
    charge();
    depth = std::move(created.value());
  }
  const rhi::Extent2D halfExtent{extent.width / 2 + extent.width % 2, extent.height / 2 + extent.height % 2};
  auto half = device_->createOffscreenTarget({.extent = halfExtent, .format = rhi::Format::Rgba8Unorm,
      .sampled = true, .debugName = ATL_DEBUG_NAME("ao_half_visibility"), .allocation = allocation});
  if (half.isErr()) return half.error() == rhi::OffscreenTargetCreateError::BudgetExceeded ? "ao-budget" : "ao-allocation";
  charge();
  auto full = device_->createOffscreenTarget({.extent = extent, .format = rhi::Format::Rgba8Unorm,
      .sampled = true, .debugName = ATL_DEBUG_NAME("ao_visibility"), .allocation = allocation});
  if (full.isErr()) return full.error() == rhi::OffscreenTargetCreateError::BudgetExceeded ? "ao-budget" : "ao-allocation";
  charge();
  auto halfTarget = half.value()->acquireTarget();
  auto fullTarget = full.value()->acquireTarget();
  if (halfTarget.isErr() || fullTarget.isErr()) return "ao-allocation";
  resources.depth = std::move(depth);
  resources.halfImage = std::move(half.value());
  resources.fullImage = std::move(full.value());
  resources.halfTarget = std::move(halfTarget.value());
  resources.fullTarget = std::move(fullTarget.value());
  return {};
}

renderer::AmbientOcclusionInput RuntimeApplication::ambientOcclusionInput(AmbientOcclusionResources& resources,
    const CameraMatrices& camera, rhi::Extent2D extent, std::span<const renderer::AmbientOcclusionReceiver> receivers,
    std::span<const std::uint32_t> casters) {
  // Inverse of the main camera's Vulkan perspective projection in factored form.
  const auto& p = camera.projection;
  const renderer::AmbientOcclusionConstants constants{
      {1.0f / p[0], 1.0f / p[5], p[10], p[14]}, {extent.width, extent.height}, {p[8], p[9]}};
  return {resources.depth.get(), *resources.halfTarget, *resources.fullTarget,
      resources.depth ? ambientOcclusionDepthPipeline_.get() : nullptr,
      *ambientOcclusionPipelines_[0], *ambientOcclusionPipelines_[1], *shadowMapSampler_, constants, receivers, casters};
}

std::optional<renderer::ShadowGradeOutput> RuntimeApplication::prepareShadowGradeOutput(
    rhi::Format format, const world::CameraShadowGrade& grade) {
  auto existing = shadowGradePipelines_.find(format);
  if (existing == shadowGradePipelines_.end()) {
    const bool srgb = isSrgbFormat(format);
    const auto& fragmentPath = srgb ? shadowGradeSrgbFragmentSpirvPath_ : shadowGradeUnormFragmentSpirvPath_;
    const auto fragment = loadSpirvFile(fragmentPath);
    if (!fragment) {
      ATLANTIS_LOG_ERROR("Failed to load camera shadow grade shader {}", fragmentPath);
      return std::nullopt;
    }
    const auto& vertex = srgb ? outputTransformSrgbVertexSpirv_ : outputTransformUnormVertexSpirv_;
    auto pipeline = device_->createPipeline({
        .vertexShader = {.spirvWords = vertex.data(), .wordCount = vertex.size()},
        .fragmentShader = {.spirvWords = fragment->data(), .wordCount = fragment->size()},
        .vertexInputLayout = srgb ? outputTransformSrgbVertexInputLayout_ : outputTransformUnormVertexInputLayout_,
        .colorFormat = format,
        .pushConstantSizeBytes = 16,
        .sampledTextureBindingCount = 1,
        .hasCameraUniformBinding = false,
        .hasDepthAttachment = false,
        .debugName = ATL_DEBUG_NAME("pipeline:output_transform:shadow_grade"),
    });
    if (pipeline.isErr()) {
      ATLANTIS_LOG_ERROR("Failed to create camera shadow grade output pipeline");
      return std::nullopt;
    }
    existing = shadowGradePipelines_.try_emplace(format, std::move(pipeline.value())).first;
  }
  return renderer::ShadowGradeOutput{existing->second.get(), grade.strength, grade.lower, grade.upper};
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

std::optional<renderer::LookLutOutput> RuntimeApplication::prepareLookLutOutput(
    rhi::Format format, const world::Camera& camera) {
  const auto wanted = camera.lookLutStrength > 0.0f ? camera.lookLutAsset : asset_system::AssetId{};
  if (!wanted && !requestedLookLut_) return std::nullopt;
  if (wanted != requestedLookLut_) {
    requestedLookLut_ = wanted;
    if (lookLutTexture_ && device_->waitIdle().isErr()) {
      lifecycle_.markFailed();
      return std::nullopt;
    }
    // Keep the previous table alive until its last submission retires. During a
    // successful switch only the old and new tables can be resident.
    auto next = wanted ? uploadLookLut(wanted) : nullptr;
    lookLutTexture_ = std::move(next);
    if (wanted && !lookLutTexture_)
      ATLANTIS_LOG_WARN("Camera look LUT {} unavailable; using the legacy output transform",
                        asset_system::toHexString(wanted));
  }
  if (!lookLutTexture_) return std::nullopt;

  const bool grade = camera.shadowGrade.active();
  const auto key = std::pair{format, grade};
  auto [entry, inserted] = lookLutPipelines_.try_emplace(key);
  if (inserted) {
    const bool srgb = isSrgbFormat(format);
    const auto& gradePath = srgb ? shadowGradeSrgbFragmentSpirvPath_ : shadowGradeUnormFragmentSpirvPath_;
    const auto shaderName = std::string(grade ? "shadow_look_lut_" : "look_lut_") + (srgb ? "srgb" : "unorm");
    const auto fragmentPath = (std::filesystem::path(gradePath).parent_path() / (shaderName + ".frag.spv")).string();
    const auto fragment = loadSpirvFile(fragmentPath);
    if (fragment) {
      const auto& vertex = srgb ? outputTransformSrgbVertexSpirv_ : outputTransformUnormVertexSpirv_;
      auto pipeline = device_->createPipeline({
          .vertexShader = {.spirvWords = vertex.data(), .wordCount = vertex.size()},
          .fragmentShader = {.spirvWords = fragment->data(), .wordCount = fragment->size()},
          .vertexInputLayout = srgb ? outputTransformSrgbVertexInputLayout_ : outputTransformUnormVertexInputLayout_,
          .colorFormat = format,
          .pushConstantSizeBytes = grade ? 20u : 8u,
          .sampledTextureBindingCount = 2,
          .hasCameraUniformBinding = false,
          .hasDepthAttachment = false,
          .debugName = ATL_DEBUG_NAME("pipeline:output_transform:" + shaderName),
      });
      if (pipeline.isOk()) entry->second = std::move(pipeline.value());
    }
    if (!entry->second)
      ATLANTIS_LOG_WARN("Camera look LUT pipeline {} unavailable; using the legacy output transform", shaderName);
  }
  if (!entry->second) return std::nullopt;
  return renderer::LookLutOutput{*entry->second, *lookLutTexture_, camera.lookLutStrength};
}

void RuntimeApplication::runFrame() {
  ATLANTIS_CHECK_MSG(shouldContinue(), "runFrame() called while !shouldContinue()");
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
    if (const auto* created = std::get_if<platform::SurfaceCreated>(&event)) {
      if (presentation_) {
        ATLANTIS_LOG_ERROR("SurfaceCreated observed while a Presentation already exists");
        lifecycle_.markFailed();
        continue;
      }
      auto presentationResult = atlantis::vulkan_backend::createPresentation(*device_, created->handle);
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
    }
    // Quit / FocusGained / FocusLost / ApplicationPause / ApplicationResume: no state change.
  }

  if (!presentation_ || closeRequested_ || lifecycle_.state() == RuntimeLifecycleState::Failed) {
    return;
  }

  ATL_PROFILE_SCOPE_NAMED(acquireZone, "Acquire");
  auto acquireResult = presentation_->acquireNextTarget();
  ATL_PROFILE_SCOPE_END(acquireZone);
  if (acquireResult.isErr()) {
    temporal_.valid = false;
    ATLANTIS_LOG_ERROR("acquireNextTarget() failed");
    static_cast<void>(classifyPresentationError(acquireResult.error()));  // classification result: always Unrecoverable
    lifecycle_.markFailed();
    return;
  }
  if (acquireResult.value() == nullptr) {
    temporal_.valid = false;
    return;  // zero extent, or an internally-deferred out-of-date swapchain
  }
  std::unique_ptr<atlantis::rhi::RenderTarget> target = std::move(acquireResult.value());

  // Format-change check (correction, ADR-0068 D-4, discovered during
  // Implementation -- Human Review direction, chat, 2026-09-01):
  // geometry Pipelines (fallbackMaterial_/materialResourceMap_) no
  // longer participate in format-change rebuild at all -- every one of
  // them targets the fixed HdrFormat::Rgba16Float, unconditionally,
  // created once at startup (fallbackMaterial_) or on first reference
  // (materialResourceMap_, via realizePendingMaterials(), Phase 2,
  // unaffected by which format is negotiated). Only the output-
  // transform Pipeline (D-6) still varies with the final target's real,
  // negotiated format -- built here, directly, a raw
  // Device::createPipeline() call (never a Material: no push constants,
  // no sampled-texture/sampler pair in the Material sense), and swapped
  // in only after this frame's own submit() call returns Ok (below),
  // reusing the exact real mechanism Plan 0018 Section P13 already
  // proves safe for this identical "prepare before draw, swap after
  // submit" shape (Device::submit()'s own internal
  // waitAndReleaseRetainedSubmission() has by then already confirmed
  // the PREVIOUS frame's GPU work -- the last work that could have
  // referenced the OLD output-transform Pipeline -- has finished).
  const atlantis::rhi::Format currentFormat = presentation_->metadata().format;
  std::optional<std::unique_ptr<atlantis::rhi::Pipeline>> pendingOutputTransformPipeline;
  bool formatRebuildFailedThisFrame = false;
  if (!lastSeenFormat_.has_value() || currentFormat != *lastSeenFormat_) {
    // isSrgbFormat() is the one place that decides which of the two
    // closed shader/Pipeline variants this Format needs -- the other is
    // untouched.
    const bool useSrgbVariant = isSrgbFormat(currentFormat);
    const atlantis::rhi::VertexInputLayout& outputTransformVertexLayoutRef =
        useSrgbVariant ? outputTransformSrgbVertexInputLayout_ : outputTransformUnormVertexInputLayout_;
    const std::vector<std::uint32_t>& outputTransformVertexSpirvRef =
        useSrgbVariant ? outputTransformSrgbVertexSpirv_ : outputTransformUnormVertexSpirv_;
    const std::vector<std::uint32_t>& outputTransformFragmentSpirvRef =
        useSrgbVariant ? outputTransformSrgbFragmentSpirv_ : outputTransformUnormFragmentSpirv_;
    auto outputTransformPipelineResult = device_->createPipeline(
        {.vertexShader = {.spirvWords = outputTransformVertexSpirvRef.data(),
                           .wordCount = outputTransformVertexSpirvRef.size()},
         .fragmentShader = {.spirvWords = outputTransformFragmentSpirvRef.data(),
                             .wordCount = outputTransformFragmentSpirvRef.size()},
         .vertexInputLayout = outputTransformVertexLayoutRef,
         .colorFormat = currentFormat,
         .pushConstantSizeBytes = 4,  // Plan 0031
         .sampledTextureBindingCount = 1,
         .hasCameraUniformBinding = false,
         .hasDepthAttachment = false,
         .debugName = ATL_DEBUG_NAME("pipeline:output_transform")});
    if (outputTransformPipelineResult.isErr()) {
      ATLANTIS_LOG_ERROR(
          "createPipeline() (output-transform) failed during format-change rebuild -- keeping the existing "
          "outputTransform*Pipeline_ and retrying next frame");
      // lastSeenFormat_ intentionally NOT updated -- retry next frame.
      formatRebuildFailedThisFrame = true;
    } else {
      pendingOutputTransformPipeline = std::move(outputTransformPipelineResult.value());
      // lastSeenFormat_ is updated only once the swap itself actually
      // happens (after submit() succeeds, below) -- not here -- so a
      // subsequent submit() failure never leaves lastSeenFormat_ naming
      // a format outputTransform*Pipeline_ was never actually rebuilt
      // for.
    }
  }

  // Extent-change check: recreate the depth Texture and hdrColorTarget_
  // -- Pipeline is untouched (dynamic viewport/scissor). Plan 0024
  // Milestone 6: both resources share the SAME trigger and are
  // attempted independently, but lastSeenExtent_ is only ever updated
  // if BOTH succeed this frame -- if either fails, the other's own
  // freshly-created value (if any) is discarded via ordinary RAII
  // rather than partially adopted, so depthTexture_/hdrColorTarget_
  // never end up at two different extents and the shared trigger
  // correctly retries BOTH next frame, not just the one that failed.
  const Extent2D currentExtent = overlay_ ? overlayViewportExtent() : target->extent();
  if (!lastSeenExtent_.has_value() || !(currentExtent == *lastSeenExtent_)) {
#ifdef ATLANTIS_DEFERRED_FRAME
    rhi::AllocationLimit ordinaryDepthLimit{UINT64_MAX};
    const auto retiringPlanarBytes = planarResources_.allocationBytes();
    if (renderPathRequest_ == RenderPath::Deferred && retiringPlanarBytes) {
      ATLANTIS_LOG_INFO("Planar resize retired_bytes={}", retiringPlanarBytes);
      planarResources_ = {};
    }
    const auto retiringGiBytes = deferredLive_.gi.bytes;
    const auto retiringDeferredBytes = (deferredLive_.resolve ? depthOfField_.colorBytes : 0) + retiringGiBytes;
    if (diffuseGi_.imageBytes) {
      diffuseGi_ = {};
      diffuseGiDraws_.clear();
    }
    std::uint64_t beforeResizeBytes = 0;
    std::uint64_t retainedResizeBytes = 0;
    if (retiringDeferredBytes) {
      beforeResizeBytes = deferredLiveBytes_ + std::min(ordinaryDepthBytes_, deferredLive_.depthBytes);
      // Presentation acquisition settled work using the old effect targets.
      deferredLiveBytes_ -= retiringDeferredBytes;
      retainedResizeBytes = beforeResizeBytes - retiringDeferredBytes;
      depthOfField_ = {};
      deferredLive_.gi = {};
      deferredKey_.reset();
      ordinaryDepthLimit.maxBytes = kDeferredPeakBudget - retainedResizeBytes;
    }
#endif
    auto newTextureResult = device_->createTexture(
        {.extent = currentExtent, .format = DepthFormat::D32Sfloat, .debugName = ATL_DEBUG_NAME("depth")
#ifdef ATLANTIS_DEFERRED_FRAME
         , .allocation = renderPathRequest_ == RenderPath::Deferred ? &ordinaryDepthLimit : nullptr
#endif
        });
#ifdef ATLANTIS_DEFERRED_FRAME
    if (retiringDeferredBytes) {
      const auto peak = std::max(beforeResizeBytes, retainedResizeBytes + ordinaryDepthLimit.committedBytes);
      ATLANTIS_LOG_INFO("Deferred {} resize peak_bytes={} retained_bytes={} new_depth_bytes={}",
                        retiringGiBytes ? "SSGI" : "DoF", peak, retainedResizeBytes, ordinaryDepthLimit.committedBytes);
    }
#endif
    auto newHdrColorTargetResult = device_->createHdrColorTarget({.extent = currentExtent, .debugName = ATL_DEBUG_NAME("hdr_color")});
    // Plan 0044 P9: the bloom targets follow the HDR target's extent,
    // under the same all-or-nothing adoption -- only when the scene wants
    // bloom.
    std::optional<atlantis::Result<atlantis::renderer::BloomTargets, atlantis::renderer::CreateBloomTargetsError>>
        newBloomTargetsResult;
    if (sceneWantsBloom_) newBloomTargetsResult.emplace(atlantis::renderer::createBloomTargets(*device_, currentExtent));
    const bool bloomTargetsFailed = newBloomTargetsResult.has_value() && newBloomTargetsResult->isErr();
    if (newTextureResult.isErr() || newHdrColorTargetResult.isErr() || bloomTargetsFailed) {
      if (bloomTargetsFailed) {
        ATLANTIS_LOG_ERROR(
            "createBloomTargets() failed during resize -- keeping the existing bloom targets and retrying next frame");
      }
      if (newTextureResult.isErr()) {
        ATLANTIS_LOG_ERROR(
            "createTexture() (depth) failed during resize -- keeping the existing depth Texture and retrying next "
            "frame");
      }
      if (newHdrColorTargetResult.isErr()) {
        ATLANTIS_LOG_ERROR(
            "createHdrColorTarget() failed during resize -- keeping the existing HdrColorTarget and retrying next "
            "frame");
      }
      // lastSeenExtent_ intentionally NOT updated -- retry both next frame.
    } else {
      depthTexture_ = std::move(newTextureResult.value());
#ifdef ATLANTIS_DEFERRED_FRAME
      ordinaryDepthBytes_ = ordinaryDepthLimit.committedBytes;
      deferredFallbackDepthBytes_ = 0;
#endif
      hdrColorTarget_ = std::move(newHdrColorTargetResult.value());
      if (newBloomTargetsResult.has_value()) {
        bloomTargets_.reset();  // BloomTargets is move-only and not default-constructible
        bloomTargets_.emplace(std::move(newBloomTargetsResult->value()));
      }
      lastSeenExtent_ = currentExtent;
    }
  }

  // Plan 0024 Milestone 6 (correction, ADR-0068 D-4): fallbackMaterial_
  // is now always valid once RuntimeApplication reaches Running --
  // created once at startup (initializeSteps()), never format-
  // dependent, never rebuilt -- so no effective-vs-stale distinction is
  // needed for it any more (contrast effectiveOutputTransformPipeline
  // below, which still has one, since IT is still format-dependent).
  //
  // effectiveOutputTransformPipeline: the just-built candidate this
  // frame if a rebuild succeeded, otherwise whichever of
  // outputTransformUnormPipeline_/...SrgbPipeline_ currently matches
  // lastSeenFormat_ -- but ONLY when this frame's own format-change
  // check did not just fail (formatRebuildFailedThisFrame): if it did,
  // currentFormat is BY CONSTRUCTION different from lastSeenFormat_
  // (that mismatch is what entered the format-change branch above), so
  // the stale, lastSeenFormat_-built Pipeline would not match this
  // frame's real target format either -- falling through to nullptr
  // (handled by the guard below, which skips the whole frame) is the
  // only safe outcome, not a reuse of a Pipeline built for a format
  // this frame's real target no longer has.
  atlantis::rhi::Pipeline* effectiveOutputTransformPipeline =
      pendingOutputTransformPipeline.has_value()
          ? pendingOutputTransformPipeline->get()
          : (!formatRebuildFailedThisFrame && lastSeenFormat_.has_value()
                 ? (isSrgbFormat(*lastSeenFormat_) ? outputTransformSrgbPipeline_.get()
                                                    : outputTransformUnormPipeline_.get())
                 : nullptr);

  if (!fallbackMaterial_ || !effectiveOutputTransformPipeline || !depthTexture_ || !hdrColorTarget_) {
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
  const std::vector<LightExtractionInput> lightInputs = collectLights(*scene_, localShadowLight_);
  float shadowDepthOffset = 0.0f;
  float shadowWidth = 16.0f;
  const auto lightingResult = extractFrameLightingData(lightInputs, &shadowDepthOffset, &shadowWidth);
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
  ATL_PROFILE_VALUE("lights_directional", lightingResult.value().directionalLightCount);
  ATL_PROFILE_VALUE("lights_point", lightingResult.value().pointLightCount);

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
  const std::array<float, 3> cameraWorldPosition{cameraWorldPositionData->x, cameraWorldPositionData->y,
                                                 cameraWorldPositionData->z};

  // Plan 0025/P3: the final 144 bytes are SH9 float4 coefficients. During
  // first-frame realization they come from the still-owned CPU payload; on
  // later frames the persistent environment aggregate retains the small
  // uniform payload after the large CPU texture arrays have been released.
  float* irradianceSh = cameraData + kCameraUniformIrradianceShOffsetBytes / sizeof(float);
  const std::array<float, 36>* irradianceShSource = nullptr;
  if (environmentData_.has_value()) {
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
  const bool hasDirectionalLight = lightingResult.value().directionalLightCount > 0;
  Mat4 lightSpaceView = identityMatrix();
  Mat4 lightSpaceProjection = identityMatrix();
  if (hasDirectionalLight) {
    const auto& gpuDirection = lightingResult.value().directionalLights[0].direction;
    const CameraMatrices lightSpaceMatrices =
        computeShadowLightSpaceMatrices(Vec3{gpuDirection[0], gpuDirection[1], gpuDirection[2]}, shadowDepthOffset, shadowWidth);
    lightSpaceView = lightSpaceMatrices.view;
    lightSpaceProjection = lightSpaceMatrices.projection;
  }
  float* lightSpaceTail = cameraData + kCameraUniformLightSpaceOffsetBytes / sizeof(float);
  std::memcpy(lightSpaceTail, lightSpaceView.data(), sizeof(float) * 16);
  std::memcpy(lightSpaceTail + 16, lightSpaceProjection.data(), sizeof(float) * 16);
  auto* shadowLightSpaceData = static_cast<float*>(shadowLightSpaceBuffer_->mappedData());
  std::memcpy(shadowLightSpaceData, lightSpaceView.data(), sizeof(float) * 16);
  std::memcpy(shadowLightSpaceData + 16, lightSpaceProjection.data(), sizeof(float) * 16);

  // Plan 0043 P5 (Spec 0043 R5): the FogData tail, from the active
  // camera, written unconditionally every frame -- density 0 (off) when
  // the scene declares no fog.
  auto* fogData = reinterpret_cast<FogData*>(cameraData + kCameraUniformFogOffsetBytes / sizeof(float));
  *fogData = extractFogData(cameraComponent.fog);

  // Plan 0061 Stage 2 (ADR-0122 D1-D2): the cluster masks, built on this thread from the lighting and
  // camera matrices written above, into the region after FogData.
  {
    ATL_PROFILE_SCOPE("ClusterBuild");
    // Built into a CPU-side local, then copied once: the mapped block is only ever written, never read back.
    const ClusterLightData clusterLightData =
        buildClusterLightData(lightingResult.value(), extractionResult.value());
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

  const auto lookLut = prepareLookLutOutput(currentFormat, cameraComponent);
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
    realizedCandidates =
        realizePendingMaterials(*device_, *commandList, unlitTexturedVertexInputLayout_, unlitTexturedVertexSpirv_,
                                 unlitTexturedFragmentSpirv_, litTexturedVertexInputLayout_,
                                 litTexturedVertexSpirv_, litTexturedFragmentSpirv_, pbrDirectLitVertexInputLayout_,
                                 pbrDirectLitVertexSpirv_, pbrDirectLitFragmentSpirv_, pbrIblVertexInputLayout_,
                                 pbrIblVertexSpirv_, pbrIblFragmentSpirv_, pbrDirectLitNormalMapVertexInputLayout_,
                                 pbrDirectLitNormalMapVertexSpirv_, pbrDirectLitNormalMapFragmentSpirv_,
                                 pbrIblNormalMapVertexInputLayout_, pbrIblNormalMapVertexSpirv_,
                                 pbrIblNormalMapFragmentSpirv_, pbrClearcoatIblVertexInputLayout_,
                                 pbrClearcoatIblVertexSpirv_, pbrClearcoatIblFragmentSpirv_,
                                 pbrClearcoatIblNormalMapVertexInputLayout_, pbrClearcoatIblNormalMapVertexSpirv_,
                                 pbrClearcoatIblNormalMapFragmentSpirv_, pbrSheenIblVertexInputLayout_,
                                 pbrSheenIblVertexSpirv_, pbrSheenIblFragmentSpirv_,
                                 pbrSheenIblNormalMapVertexInputLayout_, pbrSheenIblNormalMapVertexSpirv_,
                                 pbrSheenIblNormalMapFragmentSpirv_, pbrAnisotropicIblVertexInputLayout_,
                                 pbrAnisotropicIblVertexSpirv_, pbrAnisotropicIblFragmentSpirv_,
                                 pbrAnisotropicIblNormalMapVertexInputLayout_, pbrAnisotropicIblNormalMapVertexSpirv_,
                                 pbrAnisotropicIblNormalMapFragmentSpirv_, environmentEnabled, pendingMaterialIds,
                                 sampledTextureResourceMap_, materialDataMap_, textureDataMap_,
                                 *defaultEmissiveTexture_, packedFragmentSpirv_, packedNormalFragmentSpirv_,
                                 occlusionFragmentSpirv_, occlusionPackedFragmentSpirv_, occlusionNormalFragmentSpirv_,
                                 occlusionNormalPackedFragmentSpirv_
#ifdef ATLANTIS_OPAQUE_PROBE
                                 , probeDeferred_ ? &probeWriterShaders_ : nullptr
#endif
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
  std::vector<DrawItem> drawItems;
  // Realize resources from the full scene above so ordinary captures remain complete.
  const auto visible = !gameView && filteredViewportDraw()
      ? std::optional{collectVisibleRenderables(*scene_, [this](auto entity) { return viewportVisible(entity); })}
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
      item.mesh = &meshResourceMap_.at(renderable.renderable.meshAsset);
      item.material = resolvedMaterial;
      item.objectToWorld = renderable.worldMatrix;
      if constexpr (selectReceiver) item.planarReceiver = isPlanarReceiver(renderable);
      drawItems.push_back(item);
    }
  };
  if (planarReceiver_) {
    appendDrawItems.template operator()<true>();
  } else {
    appendDrawItems.template operator()<false>();
  }
  std::optional<renderer::LocalShadowInput> localShadow;
  if (frameLighting.localShadowPointSlot && !localShadowUnavailable_) {
    if (!localShadowAtlas_) localShadowAtlas_ = createLocalShadowAtlas("point-shadow-atlas");
    if (localShadowAtlas_ && prepareLocalShadowPipelines(drawItems, frameLighting)) {
      // DrawItems carry scene visibility and no view-frustum rejection.
      if (const auto input = localShadowInput(frameLighting, localShadowAtlas_.get(), drawItems))
        localShadow.emplace(*input);
    } else {
      localShadowUnavailable_ = true;
      logLocalShadowFallback();
    }
  }
#ifdef ATLANTIS_DEFERRED_FRAME
  bool deferredFrame = false;
  if (renderPathRequest_ == RenderPath::Deferred) {
    const unsigned lighting = ((environmentCandidate || environmentLightingResources_) ? 1U : 0U) |
        (localShadow ? 2U : 0U);
    deferredFrame = prepareDeferredLive(cameraComponent, currentExtent, drawItems, lighting,
                                        !realizedCandidates.empty(), frameLighting.localShadowPointSlot && !localShadow,
                                        extractionResult.value());
    if (lifecycle_.state() == RuntimeLifecycleState::Failed) return;
  } else if (!deferredForwardReported_) {
    reportRenderPath("live", currentExtent, RenderPath::Forward, false,
        renderPathRequest_.has_value() ? "explicit-forward" : "default-forward", 0);
    deferredForwardReported_ = true;
  }
#endif
  if (!localShadow) frameLighting.localShadowPointSlot = 0;
  *lightingData = frameLighting;
  ATL_PROFILE_VALUE("uniform_write_bytes", kCameraUniformBufferSizeBytes + 128);  // camera buffer + light-space buffer
  CameraMatrices beautyCamera = extractionResult.value();
  std::optional<renderer::TemporalAntialiasingInput> temporal;
  std::array<float, 2> jitter{};
  std::uint64_t content = 0;
  const bool wantsDof = cameraComponent.depthOfField.active();
  if (cameraComponent.temporalAntialiasing) {
    bool ready = false;
#ifdef ATLANTIS_DEFERRED_FRAME
    if (deferredFrame) {
      ready = true;
    } else
#endif
    {
      const bool blend = std::ranges::any_of(drawItems, [](const auto& item) {
        return item.material->alphaMode() == renderer::MaterialAlphaMode::Blend;
      });
      rhi::AllocationLimit* limit = nullptr;
#ifdef ATLANTIS_DEFERRED_FRAME
      rhi::AllocationLimit fallbackBudget{};
      if (renderPathRequest_ == RenderPath::Deferred) {
        const auto retained = temporal_.extent == currentExtent
            ? temporal_.historyBytes + temporal_.compositionBytes : 0;
        const auto live = retained + ambientOcclusion_.allocationBytes + deferredFallbackDepthBytes_ +
            depthOfField_.colorBytes + depthOfField_.continuationBytes + diffuseGi_.imageBytes;
        const auto peak = diffuseGi_.imageBytes ? kDeferredExtendedPeakBudget : kDeferredPeakBudget;
        fallbackBudget.maxBytes = peak - std::min(live, peak);
        limit = &fallbackBudget;
      }
#endif
      ready = prepareTemporalResources(temporal_, depthTexture_, currentExtent, blend, limit);
#ifdef ATLANTIS_DEFERRED_FRAME
      if (limit) deferredFallbackDepthBytes_ = std::max(deferredFallbackDepthBytes_, temporal_.depthBytes);
#endif
    }
    if (ready) {
      content = temporalContent(drawItems, frameLighting, shadowDepthOffset, shadowWidth, *fogData);
      if (temporal_.scene != sceneGeneration_ || temporal_.entity != activeCameraEntity_ ||
          temporal_.source != temporalSource || temporal_.previousProjection != beautyCamera.projection ||
          temporal_.content != content || environmentCandidate.has_value() ||
          detail::temporalCut(temporal_.previousWorld, cameraWorldMatrix, temporal_.previousView, beautyCamera.view)) {
        temporal_.valid = false;
      }
      if (temporal_.valid) {
        const unsigned index = temporal_.sample % 8 + 1;
        jitter = {detail::kTemporalJitterAmplitude * (detail::temporalHalton(index, 2) - 0.4453125f),
                  detail::kTemporalJitterAmplitude * (detail::temporalHalton(index, 3) - 0.5000000f)};
        beautyCamera.projection[8] -= 2.0f * jitter[0] / currentExtent.width;
        beautyCamera.projection[9] -= 2.0f * jitter[1] / currentExtent.height;
        std::memcpy(cameraData + 16, beautyCamera.projection.data(), sizeof(Mat4));
      } else {
        temporal_.sample = 0;
      }
      temporal.emplace(temporalInput(temporal_, beautyCamera, extractCameraWorldPosition(cameraWorldMatrix)));
    }
  } else if (temporal_.history[0] || temporal_.unavailable) {
    temporal_ = {};
  }
#ifdef ATLANTIS_DEFERRED_FRAME
  const auto retainedEffects = !deferredFrame ? temporal_.historyBytes + temporal_.compositionBytes +
      deferredFallbackDepthBytes_ + depthOfField_.colorBytes + depthOfField_.continuationBytes : 0;
  const auto fallbackPeak = diffuseGi_.imageBytes ? kDeferredExtendedPeakBudget : kDeferredPeakBudget;
  const auto fallbackAoRoom = fallbackPeak - std::min(retainedEffects + diffuseGi_.imageBytes, fallbackPeak);
  bool changedTemporalAo = false;
#endif
  auto ao = cameraComponent.ambientOcclusion
#ifdef ATLANTIS_DEFERRED_FRAME
      && !deferredFrame
#endif
      ? prepareAmbientOcclusion(ambientOcclusion_, ambientOcclusionDraws_, drawItems, beautyCamera,
                                currentExtent, localShadow.has_value(), false
#ifdef ATLANTIS_DEFERRED_FRAME
                                , renderPathRequest_ == RenderPath::Deferred ? &fallbackAoRoom : nullptr
#endif
                                )
      : std::nullopt;
#ifdef ATLANTIS_DEFERRED_FRAME
  if (deferredFrame && deferredLive_.ao.halfImage) {
    ao.emplace(ambientOcclusionInput(deferredLive_.ao, beautyCamera, currentExtent, {}, deferredAoDraws_.depthCasters));
  }
  if (renderPathRequest_ == RenderPath::Deferred) {
    const auto disposition = describeAo(cameraComponent.ambientOcclusion, ao ? &*ao : nullptr);
    if (cameraComponent.temporalAntialiasing) {
      changedTemporalAo = temporal_.aoDisposition != disposition;
      temporal_.aoDisposition = disposition;
    }
    if (liveAoDisposition_ != disposition) {
      ATLANTIS_LOG_INFO("AO path view=live route={} requested={} depth={} ao_bytes={}",
          deferredFrame ? "deferred" : "forward", cameraComponent.ambientOcclusion ? "on" : "off",
          disposition, deferredFrame ? deferredLive_.ao.allocationBytes : ambientOcclusion_.allocationBytes);
      liveAoDisposition_ = disposition;
    }
    const auto temporalDisposition = temporal ? std::string_view{"active"} :
        cameraComponent.temporalAntialiasing ? temporal_.refusal : std::string_view{"off"};
    if (liveTemporalDisposition_ != temporalDisposition) {
      ATLANTIS_LOG_INFO("TAA path view=live route={} requested={} effective={} reason={} history_bytes={}",
          deferredFrame ? "deferred" : "forward", cameraComponent.temporalAntialiasing ? "on" : "off",
          temporal ? "active" : "off", temporalDisposition, temporal_.historyBytes);
      liveTemporalDisposition_ = temporalDisposition;
    }
  }
#endif
  if (!cameraComponent.ambientOcclusion && (ambientOcclusion_.depth || ambientOcclusion_.unavailable)) {
    ambientOcclusion_.retire();
    ambientOcclusionDraws_ = {};
  }
  rhi::AllocationLimit* giLimit = nullptr;
#ifdef ATLANTIS_DEFERRED_FRAME
  rhi::AllocationLimit fallbackGiBudget{};
  if (!deferredFrame && cameraComponent.screenSpaceDiffuseGi && renderPathRequest_ == RenderPath::Deferred) {
    const auto retained = retainedEffects + ambientOcclusion_.allocationBytes + diffuseGi_.imageBytes;
    fallbackGiBudget.maxBytes = kDeferredExtendedPeakBudget - std::min(retained, kDeferredExtendedPeakBudget);
    giLimit = &fallbackGiBudget;
  }
#endif
  auto diffuseGi = cameraComponent.screenSpaceDiffuseGi
#ifdef ATLANTIS_DEFERRED_FRAME
      && !deferredFrame
#endif
      ? prepareDiffuseGi(diffuseGi_, diffuseGiDraws_, depthTexture_, drawItems, beautyCamera, currentExtent,
                         ao ? &*ao : nullptr, localShadow.has_value(), temporal.has_value(), false, giLimit)
      : std::nullopt;
  bool effectiveGi = diffuseGi.has_value();
#ifdef ATLANTIS_DEFERRED_FRAME
  if (giLimit) deferredFallbackDepthBytes_ = std::max(deferredFallbackDepthBytes_, diffuseGi_.depthBytes);
  effectiveGi |= deferredFrame && deferredLive_.gi.trace != nullptr;
  if (renderPathRequest_ == RenderPath::Deferred) {
    const auto disposition = effectiveGi ? std::string_view{"active"} :
        !cameraComponent.screenSpaceDiffuseGi ? std::string_view{"off"} :
        deferredFrame ? deferredLive_.gi.refusal : diffuseGi_.refusal;
    if (liveGiDisposition_ != disposition) {
      ATLANTIS_LOG_INFO("SSGI path view=live route={} requested={} effective={} reason={} gi_bytes={}",
          deferredFrame ? "deferred" : "forward", cameraComponent.screenSpaceDiffuseGi ? "on" : "off",
          effectiveGi ? "active" : "off", disposition,
          deferredFrame ? deferredLive_.gi.bytes : diffuseGi_.imageBytes);
      liveGiDisposition_ = disposition;
    }
  }
#endif
  if (!cameraComponent.screenSpaceDiffuseGi && (diffuseGi_.images[0] || diffuseGi_.unavailable)) {
    diffuseGi_ = {};
    diffuseGiDraws_.clear();
  }
  if (temporal && (temporal_.diffuseGi != effectiveGi
#ifdef ATLANTIS_DEFERRED_FRAME
      || changedTemporalAo
#endif
      )) {
    temporal_.valid = false;
    temporal_.sample = 0;
    jitter = {};
    beautyCamera = extractionResult.value();
    std::memcpy(cameraData + 16, beautyCamera.projection.data(), sizeof(Mat4));
    temporal.emplace(temporalInput(temporal_, beautyCamera, extractCameraWorldPosition(cameraWorldMatrix)));
    const std::array offset{beautyCamera.projection[8], beautyCamera.projection[9]};
    if (ao) ao->constants.projectionOffset = offset;
    if (diffuseGi) diffuseGi->constants.projection.projectionOffset = offset;
  }
  bool existingBlendTarget = temporal && temporal->composition;
  rhi::AllocationLimit* dofLimit = nullptr;
#ifdef ATLANTIS_DEFERRED_FRAME
  rhi::AllocationLimit fallbackDofBudget{};
  if (wantsDof && renderPathRequest_ == RenderPath::Deferred) {
    if (deferredFrame) {
      existingBlendTarget = true;
    } else {
      const auto live = retainedEffects + ambientOcclusion_.allocationBytes + diffuseGi_.imageBytes;
      const auto peak = diffuseGi_.imageBytes ? kDeferredExtendedPeakBudget : kDeferredPeakBudget;
      fallbackDofBudget.maxBytes = peak - std::min(live, peak);
      dofLimit = &fallbackDofBudget;
    }
  }
#endif
  const auto dof = wantsDof
      ? prepareDepthOfField(depthOfField_, depthTexture_, currentExtent, cameraComponent.depthOfField,
                            beautyCamera, drawItems, existingBlendTarget, false, dofLimit)
      : std::nullopt;
#ifdef ATLANTIS_DEFERRED_FRAME
  if (dofLimit) deferredFallbackDepthBytes_ = std::max(deferredFallbackDepthBytes_, depthOfField_.depthBytes);
  if (renderPathRequest_ == RenderPath::Deferred) {
    const auto disposition = dof ? std::string_view{"active"} :
        wantsDof ? depthOfField_.refusal : std::string_view{"off"};
    if (liveDofDisposition_ != disposition) {
      ATLANTIS_LOG_INFO("DoF path view=live route={} requested={} effective={} reason={} dof_bytes={}",
          deferredFrame ? "deferred" : "forward", wantsDof ? "on" : "off", dof ? "active" : "off",
          disposition, depthOfField_.colorBytes + depthOfField_.continuationBytes);
      liveDofDisposition_ = disposition;
    }
  }
#endif
  if (!wantsDof && (depthOfField_.color || depthOfField_.unavailable))
    depthOfField_ = {};
  if (!temporal && !diffuseGi && !dof && depthTexture_->isSampleable()
#ifdef ATLANTIS_OPAQUE_PROBE
      && !probeDeferred_
#endif
#ifdef ATLANTIS_DEFERRED_FRAME
      && !deferredFrame
#endif
     ) {
    auto ordinary = device_->createTexture({.extent = currentExtent, .debugName = ATL_DEBUG_NAME("scene_depth")});
    if (ordinary.isOk()) {
      depthTexture_ = std::move(ordinary.value());
#ifdef ATLANTIS_DEFERRED_FRAME
      deferredFallbackDepthBytes_ = 0;
#endif
    }
  }

  std::optional<renderer::PlanarReflectionInput> planar;
#ifndef ATLANTIS_OPAQUE_PROBE
  if (planarReceiver_) {
    std::optional<std::uint64_t> planarRoom;
    std::uint64_t planarOccupied = 0;
    bool planarDeferred = false;
#ifdef ATLANTIS_DEFERRED_FRAME
    planarDeferred = deferredFrame;
    if (renderPathRequest_ == RenderPath::Deferred) {
      planarOccupied = deferredFrame
          ? deferredLiveBytes_ + std::min(ordinaryDepthBytes_, deferredLive_.depthBytes)
          : ambientOcclusion_.allocationBytes + temporal_.historyBytes + temporal_.compositionBytes +
                deferredFallbackDepthBytes_ + depthOfField_.colorBytes + depthOfField_.continuationBytes +
                diffuseGi_.imageBytes;
      planarRoom = kDeferredExtendedPeakBudget - std::min(planarOccupied, kDeferredExtendedPeakBudget);
    }
#endif
    const auto previousPlanarBytes = planarResources_.allocationBytes();
    auto view = preparePlanarReflection(planarResources_, drawItems, extractionResult.value(),
        extractCameraWorldPosition(cameraWorldMatrix), currentExtent, false, false, planarRoom);
    if (livePlanarDisposition_ != planarResources_.disposition ||
        previousPlanarBytes != planarResources_.allocationBytes()) {
      reportPlanarPath("live", planarDeferred, view.has_value(), planarResources_, planarOccupied);
      livePlanarDisposition_ = planarResources_.disposition;
    }
    if (view) {
      view->screenToUv[2] -= jitter[0] * view->screenToUv[0];
      view->screenToUv[3] -= jitter[1] * view->screenToUv[1];
      planar.emplace(writePlanarReflection(planarResources_, *view, *cameraBuffer_));
    }
  }
#endif
  ATL_PROFILE_SCOPE_END(extractionZone3);
  ATL_PROFILE_VALUE("renderables_drawn", drawItems.size());
  ATL_PROFILE_VALUE("renderables_culled", 0);  // Primary view still uses the existing extraction.

  std::optional<atlantis::renderer::EnvironmentLighting> environmentLightingView;
  if (environmentCandidate.has_value()) {
    environmentLightingView.emplace(environmentCandidate->resources.borrowedView());
  } else if (environmentLightingResources_.has_value()) {
    environmentLightingView.emplace(environmentLightingResources_->borrowedView());
  }

  // Plan 0044 P9: a BloomInput built from the active camera each frame --
  // only while its strength is above 0 and the bloom targets exist (they
  // do whenever the loaded scene asked for bloom, sceneWantsBloom_). With
  // bloom off, drawFrame() declares no bloom pass at all.
  std::optional<atlantis::renderer::BloomInput> bloomInput;
  if (cameraComponent.bloom.strength > 0.0f && bloomTargets_.has_value() && bloomPipelines_[0]) {
    bloomInput.emplace(atlantis::renderer::BloomInput{.targets = *bloomTargets_,
                                                      .strength = cameraComponent.bloom.strength,
                                                      .threshold = cameraComponent.bloom.threshold});
    for (std::size_t i = 0; i < bloomPipelines_.size(); ++i) bloomInput->pipelines[i] = bloomPipelines_[i].get();
  }

  std::optional<renderer::ShadowGradeOutput> shadowGrade;
  if (cameraComponent.shadowGrade.active()) {
    shadowGrade = prepareShadowGradeOutput(currentFormat, cameraComponent.shadowGrade);
    if (!shadowGrade) return;
  }

  // Plan 0066 P4, the named place (ADR-0132 D4, ADR-0133 D5): with a Viewport
  // overlay to draw, the scene stops in ColorAttachmentOutput and the overlay
  // continues from drawFrame()'s reported end states to the scene's final
  // state; without one, drawFrame() is called exactly as before.
  const atlantis::rhi::ResourceState sceneFinalState =
      overlay_ ? atlantis::rhi::ResourceState::ShaderRead : atlantis::rhi::ResourceState::PresentSource;
  const std::optional<atlantis::renderer::ViewportOverlayDrawList> viewportOverlayList =
      !gameView && viewportOverlay_.has_value() ? viewportOverlayDrawList(*viewportOverlay_, currentFormat, filteredViewportDraw()) : std::nullopt;
#ifdef ATLANTIS_DEFERRED_FRAME
  std::optional<renderer::OpaqueProbeInput> deferred;
  std::optional<renderer::DeferredDiffuseGiInput> deferredGi;
  renderer::ScreenSpaceDiffuseGiConstants deferredGiConstants{};
  if (deferredFrame) {
    if (deferredLive_.gi.trace) {
      deferredGiConstants = diffuseGiConstants(beautyCamera, currentExtent);
      auto& gi = deferredLive_.gi;
      deferredGi.emplace(renderer::DeferredDiffuseGiInput{*gi.trace, *gi.composition, *gi.tracePipeline,
          *gi.compositionPipeline, deferredGiConstants});
    }
    std::array<rhi::HdrColorTarget*, 3> records{};
    std::ranges::transform(deferredLive_.records, records.begin(), [](const auto& ptr) { return ptr.get(); });
    auto inverseProjection = inverseProbeRelativeProjection(beautyCamera);
    if (jitter != std::array<float, 2>{})
      inverseProjection = detail::offsetRelativeProjection(inverseProjection, beautyCamera.projection);
    const renderer::OpaqueProbeConstants constants{inverseProjection,
                                                   {1.0f / currentExtent.width, 1.0f / currentExtent.height}};
    const auto receivers = ao ? std::span<const std::uint8_t>(deferredAoDraws_.receivers) : std::span<const std::uint8_t>{};
    deferred.emplace(renderer::OpaqueProbeInput{records, *deferredLive_.resolve, *deferredLive_.sampler,
        constants, deferredLive_.blend.get(), deferredLive_.copy.get(), true, receivers,
        deferredGi ? &*deferredGi : nullptr});
  }
#endif
#ifdef ATLANTIS_OPAQUE_PROBE
  std::optional<renderer::OpaqueProbeInput> opaqueProbe;
  if (probeDeferred_) {
    const unsigned resolveKey = (environmentLightingView ? 1U : 0U) | (localShadow ? 2U : 0U);
    if (!prepareOpaqueProbe(currentExtent, drawItems, resolveKey)) {
      lifecycle_.markFailed();
      return;
    }
    std::array<rhi::HdrColorTarget*, 3> records{};
    std::ranges::transform(probeRecords_, records.begin(), [](const auto& ptr) { return ptr.get(); });
    const renderer::OpaqueProbeConstants constants{inverseProbeRelativeProjection(beautyCamera),
        {1.0f / currentExtent.width, 1.0f / currentExtent.height}};
    opaqueProbe.emplace(renderer::OpaqueProbeInput{records, *probeResolvers_[resolveKey], *probeSampler_, constants});
  } else if (!prepareOpaqueProbe(currentExtent, drawItems, 0)) {
    lifecycle_.markFailed();
    return;
  }
#endif
  const atlantis::renderer::FrameEndStates sceneEnd = renderer_.drawFrame(*commandList, overlay_ ? overlayViewportTarget() : *target, *depthTexture_, *cameraBuffer_, drawItems,
                       viewportOverlayList ? atlantis::rhi::ResourceState::ColorAttachmentOutput : sceneFinalState, *hdrColorTarget_, *fullscreenTriangleVertexBuffer_,
                       *fullscreenTriangleIndexBuffer_, *effectiveOutputTransformPipeline, *outputTransformSampler_,
                       // Plan 0031 (Spec 0031 Requirement 8/10): the active
                       // Camera's own real exposureCompensationEv -- every
                       // other caller in this repository passes 0.0f.
                       cameraComponent.exposureCompensationEv,
                       environmentLightingView.has_value() ? &*environmentLightingView : nullptr,
                       // Plan 0026 Milestone 3: already nullptr whenever !hasEnvironment
                       // (skyPipeline_ is only ever constructed inside that same
                       // condition, initializeSteps() Step 4d) -- the exact same
                       // "same condition throughout the RuntimeApplication lifetime"
                       // invariant environmentLightingView above already relies on.
                       skyPipeline_.get(), *shadowMap_, *shadowMapSampler_, *shadowCastPipeline_,
                       *shadowLightSpaceBuffer_,
                       // Plan 0027 Milestone 9 (ADR-0072 D-1/P6): shadowCasterDrawItems is
                       // drawItems itself when a directional light is configured this
                       // frame, an empty span otherwise -- hasDirectionalLight was already
                       // computed above, alongside the light-space buffer writes it also
                       // gates.
                       hasDirectionalLight ? std::span<const DrawItem>(drawItems) : std::span<const DrawItem>(),
                       cameraWorldPosition, bloomInput.has_value() ? &*bloomInput : nullptr,
                       localShadow ? &*localShadow : nullptr, planar ? &*planar : nullptr,
                       shadowGrade ? &*shadowGrade : nullptr, ao ? &*ao : nullptr, temporal ? &*temporal : nullptr, diffuseGi ? &*diffuseGi : nullptr,
                       lookLut ? &*lookLut : nullptr, dof ? &*dof : nullptr
#ifdef ATLANTIS_OPAQUE_PROBE
                       , opaqueProbe ? &*opaqueProbe : nullptr
#elif defined(ATLANTIS_DEFERRED_FRAME)
                       , deferred ? &*deferred : nullptr
#endif
                       , blackSkyBackground_);
  if (viewportOverlayList) {
    static_cast<void>(drawViewportOverlayInto(*commandList, overlay_ ? overlayViewportTarget() : *target, sceneEnd,
                                              sceneFinalState, extractionResult.value(), *viewportOverlayList));
  }
  if (overlay_) drawOverlayInto(*commandList, *target);

  ATL_PROFILE_SCOPE_NAMED(submitZone, "Submit");
  auto submitResult = device_->submit(std::move(commandList), *target);
  ATL_PROFILE_SCOPE_END(submitZone);
  if (submitResult.isErr()) {
    temporal_.valid = false;
    ATLANTIS_LOG_ERROR("submit() failed");
    static_cast<void>(classifySubmitError(submitResult.error()));
    lifecycle_.markFailed();
    return;
  }

  // Plan 0018 Section P13 (Human Review Approval item 2), narrowed by
  // the Plan 0024 Milestone 6 correction above to the ONE resource that
  // is still format-dependent: only now, after submit() has returned
  // Ok -- meaning Device::submit()'s own internal
  // waitAndReleaseRetainedSubmission() has already confirmed the
  // PREVIOUS frame's GPU work has finished -- is it safe to swap in the
  // rebuilt output-transform Pipeline candidate; the OLD Pipeline this
  // overwrites is destroyed here, provably safe.
  if (temporal) {
    temporal_.initialized[temporal_.next] = true;
    temporal_.next = 1 - temporal_.next;
    if (temporal_.valid) ++temporal_.sample;
    temporal_.previousClip = cameraViewProjection(extractionResult.value());
    temporal_.previousProjection = extractionResult.value().projection;
    temporal_.previousView = extractionResult.value().view;
    temporal_.previousWorld = cameraWorldMatrix;
    temporal_.scene = sceneGeneration_;
    temporal_.entity = activeCameraEntity_;
    temporal_.source = temporalSource;
    temporal_.content = content;
    temporal_.diffuseGi = effectiveGi;
    temporal_.valid = true;
  }
  ATL_PROFILE_SCOPE_NAMED(runtimeZone3, "Runtime");
  if (pendingOutputTransformPipeline.has_value()) {
    // Plan 0024 Milestone 6 (ADR-0068 D-6): isSrgbFormat(currentFormat)
    // selects which one of outputTransformUnormPipeline_/
    // ...SrgbPipeline_ this rebuild actually targeted -- the other is
    // untouched, matching the exact selection
    // pendingOutputTransformPipeline was itself built against, above.
    if (isSrgbFormat(currentFormat)) {
      outputTransformSrgbPipeline_ = std::move(*pendingOutputTransformPipeline);
    } else {
      outputTransformUnormPipeline_ = std::move(*pendingOutputTransformPipeline);
    }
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
      samplerResourceMap_.emplace(assetId, std::move(candidate.sampler));
      materialResourceMap_.emplace(assetId, std::move(candidate.material));
    }
    if (environmentCandidate.has_value()) {
      environmentLightingResources_.emplace(std::move(environmentCandidate->resources));
      environmentData_.reset();
    }
  }

  ATL_PROFILE_SCOPE_END(runtimeZone3);
  ATL_PROFILE_SCOPE_NAMED(presentZone, "Present");
  auto presentResult = presentation_->present(std::move(target), std::move(submitResult.value()));
  ATL_PROFILE_SCOPE_END(presentZone);
  if (presentResult.isErr()) {
    ATLANTIS_LOG_ERROR("present() failed");
    static_cast<void>(classifyPresentationError(presentResult.error()));
    lifecycle_.markFailed();
    return;
  }
  if (viewportVisibilityEnabled_ && !gameView) presentedVisibility_ = visibilityStamp();
  if (playtestFrame) settlePlaytest(*playtestFrame, presentResult.value());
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
  const atlantis::rhi::Format format = presentation_->metadata().format;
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
    if (!lastSeenExtent_ || lastSeenExtent_->isZero()) return R::Err(E::Unavailable);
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
  if (!active || !lastSeenExtent_ || lastSeenExtent_->width != request.width ||
      lastSeenExtent_->height != request.height) return R::Err({E::StaleView});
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
    if (!scene_->world.isValid(entity) || !viewportPickable(guid)) continue;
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
  const atlantis::renderer::UiOverlayResources resources{*overlayPipeline_,      *overlayVertexBuffer_,
                                                         *overlayIndexBuffer_,   *overlayFontAtlas_,
                                                         *overlayFontSampler_,   *overlayViewportTarget_,
                                                         *overlayViewportSampler_, isSrgbFormat(target.format())};
  renderer_.drawOverlay(commandList, target, atlantis::rhi::ResourceState::PresentSource, list, resources);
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
      if (!entity.has_value() || !scene_->world.isValid(*entity) ||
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
  const atlantis::renderer::ViewportOverlayResources resources{*viewportOverlayTestedPipeline_,
                                                               *viewportOverlayOnTopPipeline_,
                                                               *selectionMaskPipeline_,
                                                               *selectionOutlinePipeline_,
                                                               *viewportOverlayCameraBuffer_,
                                                               *viewportOverlayVertexBuffer_,
                                                               *viewportOverlayIndexBuffer_,
                                                               *fullscreenTriangleVertexBuffer_,
                                                               *fullscreenTriangleIndexBuffer_,
                                                               *selectionMaskTarget_,
                                                               *selectionMaskSampler_,
                                                               isSrgbFormat(target.format())};
  return renderer_.drawViewportOverlay(commandList, target, capturedDepth ? *capturedDepth : *depthTexture_, sceneEnd, finalState,
                                       atlantis::renderer::ViewportOverlayCamera{camera.view, camera.projection}, list,
                                       resources);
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
  // Plan 0044 P9: the bloom resources, before the HDR target and Device.
  bloomTargets_.reset();
  for (auto& pipeline : bloomPipelines_) pipeline.reset();
  lookLutPipelines_.clear();
  lookLutTexture_.reset();
  shadowGradePipelines_.clear();
  outputTransformSrgbPipeline_.reset();
  outputTransformUnormPipeline_.reset();
  outputTransformSampler_.reset();
  fullscreenTriangleIndexBuffer_.reset();
  fullscreenTriangleVertexBuffer_.reset();
  fallbackMaterial_.reset();
  shadowLightSpaceBuffer_.reset();
  planarResources_ = {};
  localShadowAtlas_.reset();
  localShadowCaster_.reset();
  localShadowReceivers_.clear();
  temporal_ = {};
  temporalResolve_.reset();
  temporalComposite_.reset();
  depthOfField_ = {};
  depthOfFieldGather_.reset();
  temporalLinear_.reset();
  diffuseGi_ = {};
  diffuseGiDraws_.clear();
  diffuseGiTrace_.reset();
  diffuseGiComposition_ = {};
  diffuseGiSky_.reset();
  ambientOcclusion_.retire();
  captureAmbientOcclusion_.retire();
  ambientOcclusionDepthPipeline_.reset();
  ambientOcclusionPipelines_ = {};
  shadowCastPipeline_.reset();
  shadowMapSampler_.reset();
  shadowMap_.reset();
#ifdef ATLANTIS_OPAQUE_PROBE
  probeResolvers_ = {};
  probeRecords_ = {};
  probeSampler_.reset();
#endif
  skyPipeline_.reset();
#ifdef ATLANTIS_DEFERRED_FRAME
  deferredLiveMaterials_.clear();
  deferredLive_.ao.retire();
  deferredLive_ = {};
#endif
  materialResourceMap_.clear();
  defaultEmissiveTexture_.reset();  // Plan 0046 Milestone 1: after the Materials borrowing it
  samplerResourceMap_.clear();
  sampledTextureResourceMap_.clear();
  hdrColorTarget_.reset();
  depthTexture_.reset();
  cameraBuffer_.reset();
  meshResourceMap_.clear();
  // Plan 0028 Human-Approved Implementation Deviation: must release after
  // Mesh/Material resources and before Device, matching this member's own
  // declared reverse-destruction-order intent (runtime_application.h) --
  // shutdown()'s own explicit sequence previously omitted this line.
  environmentLightingResources_.reset();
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

}  // namespace atlantis::runtime
