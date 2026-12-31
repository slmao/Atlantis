#pragma once

#include <atlantis/renderer/bloom.h>
#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/environment_lighting.h>
#include <atlantis/renderer/material.h>
#include <atlantis/renderer/planar_reflection.h>
#include <atlantis/renderer/renderer.h>
#include <atlantis/renderer/volumetric_fog.h>
#include <atlantis/result.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/render_target.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/shadow_map.h>
#include <atlantis/rhi/texture.h>
#include <atlantis/rhi/types.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <map>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <tuple>
#include <unordered_map>
#include <utility>
#include <vector>

namespace atlantis::renderer {

// Spec 0196 / ADR 0237: Deferred & planar VRAM budgets (preserving ADRs 0223-0230 verbatim).
inline constexpr std::uint64_t kDeferredSettledBudget = 72ULL * 1024 * 1024;
inline constexpr std::uint64_t kDeferredPeakBudget = 144ULL * 1024 * 1024;
inline constexpr std::uint64_t kDeferredTemporalBudget = 34ULL * 1024 * 1024;
inline constexpr std::uint64_t kDeferredDofBudget = 17ULL * 1024 * 1024;
inline constexpr std::uint64_t kDeferredGiBudget = 26ULL * 1024 * 1024;
inline constexpr std::uint64_t kDeferredSpecularGiBudget = 30ULL * 1024 * 1024;
inline constexpr std::uint64_t kDeferredExtendedPeakBudget = 168ULL * 1024 * 1024;
inline constexpr std::uint64_t kPlanarContextBudget = 8ULL * 1024 * 1024;

// Caller-supplied compiled SPIR-V + reflected vertex input layout.
// Keeps Atlantis Renderer free of ShaderSystem and BootstrapConfig dependencies (ADR 0237 D3).
struct ShaderPairBlob {
  rhi::VertexInputLayout layout{};
  std::vector<std::uint32_t> vertexSpirv;
  std::vector<std::uint32_t> fragmentSpirv;

  [[nodiscard]] bool populated() const noexcept { return !vertexSpirv.empty() && !fragmentSpirv.empty(); }
};

// Spec 0197 / ADR 0238 D3: ShaderSystem-free table of logical shader ID -> resolved SPIR-V paths.
// Populated by the composition root (e.g. Atlantis Runtime) from ShaderManifest so Atlantis Renderer
// remains strictly Core + RHI + RenderGraph only.
struct ShaderArtifactPaths {
  std::filesystem::path vertexSpirv;
  std::filesystem::path fragmentSpirv;
};

using ShaderArtifactTable = std::unordered_map<std::string, ShaderArtifactPaths>;
using ComputeArtifactTable = std::unordered_map<std::string, std::filesystem::path>;

struct RenderPipelineShaderSet {
  ShaderPairBlob minimalMesh;
  ShaderPairBlob unlitTextured;
  ShaderPairBlob litTextured;
  ShaderPairBlob pbrDirectLit;
  ShaderPairBlob pbrIbl;
  ShaderPairBlob pbrDirectLitNormalMap;
  ShaderPairBlob pbrIblNormalMap;
  ShaderPairBlob pbrClearcoatIbl;
  ShaderPairBlob pbrClearcoatIblNormalMap;
  ShaderPairBlob pbrSheenIbl;
  ShaderPairBlob pbrSheenIblNormalMap;
  ShaderPairBlob pbrAnisotropicIbl;
  ShaderPairBlob pbrAnisotropicIblNormalMap;
  // Spec 0313 / ADR 0347: 4-layer height-blended terrain splatting shaders (Forward IBL + DirectLit).
  ShaderPairBlob pbrTerrainSplatIbl;
  ShaderPairBlob pbrTerrainSplatDirectLit;
  // Spec 0336 / ADR 0370: 8-layer Texture2DArray terrain splatting shaders (Forward IBL + DirectLit).
  ShaderPairBlob pbrTerrainSplatArrayIbl;
  ShaderPairBlob pbrTerrainSplatArrayDirectLit;

  std::vector<std::uint32_t> packedFragmentSpirv;
  std::vector<std::uint32_t> packedNormalFragmentSpirv;
  std::vector<std::uint32_t> occlusionFragmentSpirv;
  std::vector<std::uint32_t> occlusionPackedFragmentSpirv;
  std::vector<std::uint32_t> occlusionNormalFragmentSpirv;
  std::vector<std::uint32_t> occlusionNormalPackedFragmentSpirv;

  ShaderPairBlob sky;
  ShaderPairBlob shadowCast;
  ShaderPairBlob outputTransformUnorm;
  ShaderPairBlob outputTransformSrgb;

  std::string shadowGradeUnormFragmentSpirvPath;
  std::string shadowGradeSrgbFragmentSpirvPath;

  std::optional<ShaderPairBlob> bloomDownsample;
  std::optional<ShaderPairBlob> bloomUpsample;
  std::optional<ShaderPairBlob> bloomComposite;

  // Logical-ID -> SPIR-V artifact table populated from ShaderManifest (Spec 0197 / ADR 0238).
  ShaderArtifactTable artifacts;
  // Logical-ID -> .comp.spv path populated from ShaderManifest::computeEntries (Spec 0260 / ADR 0297).
  ComputeArtifactTable computeArtifacts;

  // Legacy path fields retained for test compatibility when artifacts is not populated.
  std::filesystem::path localShadowShaderDirectory;
  std::filesystem::path deferredShaderDirectory;

  // Caller-defined main camera uniform buffer byte size (used to allocate planar mirror/receiver UBOs).
  std::size_t cameraUniformBufferBytes = 0;

  [[nodiscard]] const ShaderArtifactPaths* findArtifact(std::string_view id) const noexcept {
    if (const auto it = artifacts.find(std::string(id)); it != artifacts.end()) return &it->second;
    return nullptr;
  }

  [[nodiscard]] const std::filesystem::path* findComputeArtifact(std::string_view id) const noexcept {
    if (const auto it = computeArtifacts.find(std::string(id)); it != computeArtifacts.end()) return &it->second;
    return nullptr;
  }

  [[nodiscard]] bool hasDeferredShaders() const noexcept {
    return findArtifact("deferred/resolve_0") != nullptr || !deferredShaderDirectory.empty();
  }
};

struct ViewCameraState {
  std::array<float, 16> view{};
  std::array<float, 16> projection{};
  std::array<float, 16> worldMatrix{};
  std::array<float, 3> worldPosition{};
};

struct ViewBloomSettings {
  float strength = 0.0f;
  float threshold = 1.0f;
};

struct ViewShadowGradeSettings {
  float strength = 0.0f;
  float lower = 0.0f;
  float upper = 0.0f;
  [[nodiscard]] bool active() const noexcept { return strength > 0.0f; }
};

struct ViewDepthOfFieldSettings {
  bool active = false;
  float focusDistance = 10.0f;
  float farTransition = 10.0f;
  float farBlurRadius = 0.0f;
};

struct ViewLensSettings {
  float vignetteIntensity = 0.0f;
  float vignetteSmoothness = 0.2f;
  float vignetteRoundness = 1.0f;
  bool vignetteRounded = false;
  float chromaticAberrationIntensity = 0.0f;
  [[nodiscard]] bool active() const noexcept {
    return vignetteIntensity > 0.0f || chromaticAberrationIntensity > 0.0f;
  }
};

struct ViewAmbientOcclusionSettings {
  float intensity = 1.0f;
  float radius = 2.5f;
  float maxRadiusPixels = 80.0f;
};

// Spec 0315 / ADR 0349: DeferredResolve directional screen-space contact shadow controls.
struct ViewContactShadowSettings {
  float strength = 0.0f;
  float lengthMeters = 0.8f;
  float thicknessMeters = 0.25f;
  float distanceScale = 0.012f;
};

// Spec 0335 / ADR 0369: DeferredResolve shoreline wetness band parameters (heightMeters <= 0 disables).
struct ViewWaterWetnessSettings {
  float waterLevelY = 0.0f;
  float heightMeters = 0.0f;
  float darkening = 0.45f;
  float roughnessCap = 0.16f;
  float minX = 0.0f;
  float minZ = 0.0f;
  float maxX = 0.0f;
  float maxZ = 0.0f;
};

// Spec 0335 / ADR 0369: horizontal water plane request driving water-only planar reflection.
struct WaterPlanarRequest {
  PlanarSurface surface{};
  std::array<float, 16> surfaceToWorld{};
  float waterLevelY = 0.0f;
};

// Spec 0342 / ADR 0376: Opt-in filmic tone mapping & color grading settings (default = Reinhard identity).
struct ViewColorGradingSettings {
  ToneMapOperator toneMapOperator = ToneMapOperator::Reinhard;
  float exposureBiasEv = 0.0f;
  float contrast = 1.0f;
  float saturation = 1.0f;
  float temperature = 0.0f;
  float tint = 0.0f;
  float agxPunchy = 0.0f;
  std::array<float, 3> liftRgb{0.0f, 0.0f, 0.0f};
  std::array<float, 3> gammaRgb{1.0f, 1.0f, 1.0f};
  std::array<float, 3> gainRgb{1.0f, 1.0f, 1.0f};

  [[nodiscard]] bool isDefault() const noexcept {
    return toneMapOperator == ToneMapOperator::Reinhard && exposureBiasEv == 0.0f && contrast == 1.0f &&
           saturation == 1.0f && temperature == 0.0f && tint == 0.0f && agxPunchy == 0.0f &&
           liftRgb[0] == 0.0f && liftRgb[1] == 0.0f && liftRgb[2] == 0.0f &&
           gammaRgb[0] == 1.0f && gammaRgb[1] == 1.0f && gammaRgb[2] == 1.0f &&
           gainRgb[0] == 1.0f && gainRgb[1] == 1.0f && gainRgb[2] == 1.0f;
  }
  [[nodiscard]] bool active() const noexcept { return !isDefault(); }
};

struct ViewEffectsSettings {
  float exposureCompensationEv = 0.0f;
  ViewBloomSettings bloom{};
  ViewShadowGradeSettings shadowGrade{};
  bool ambientOcclusion = false;
  ViewAmbientOcclusionSettings ambientOcclusionParams{};
  bool temporalAntialiasing = false;
  bool screenSpaceDiffuseGi = false;
  DiffuseGiMode diffuseGiMode = DiffuseGiMode::Legacy;
  SpecularGiMode specularGiMode = SpecularGiMode::Off;
  GiQualityTier giQualityTier = GiQualityTier::High;
  GiDebugView giDebugView = GiDebugView::Off;
  ViewDepthOfFieldSettings depthOfField{};
  float lookLutStrength = 0.0f;
  const rhi::SampledTexture* lookLutTexture = nullptr;
  bool blackSkyBackground = false;
  ViewLensSettings lens{};
  ViewContactShadowSettings contactShadows{};
  ViewWaterWetnessSettings waterWetness{};
  ViewColorGradingSettings colorGrading{};
  ViewVolumetricFogSettings volumetricFog{};
};

struct ViewLocalShadowLight {
  std::array<float, 3> position{};
  float range = 0.0f;
};

struct MaterialVariantRequest {
  bool planarReceiver = false;
  bool isolated = false;
  bool deferred = false;
  bool deferredPointReceiver = false;
  const std::vector<std::uint32_t>* preparedDeferredFragment = nullptr;
  struct DiffuseGi {
    bool localShadow = false;
    bool ambientOcclusion = false;
    bool omitSpecular = false;
  };
  std::optional<DiffuseGi> diffuseGi = std::nullopt;
  // Spec 0320 / ADR 0354: DeferredBlend transparent WorldProbe GI variant (fragmentStorageBufferCount = 2).
  struct TransparentProbeGi {
    bool localShadow = false;
    bool omitSpecular = false;
  };
  std::optional<TransparentProbeGi> transparentProbeGi = std::nullopt;
};

enum class SceneRenderPipelineError {
  FullscreenVertexBufferFailed,
  FullscreenIndexBufferFailed,
  OutputTransformSamplerFailed,
  SkyPipelineFailed,
  ShadowMapFailed,
  ShadowSamplerFailed,
  ShadowCastPipelineFailed,
  ShadowLightSpaceBufferFailed,
  BloomPipelineFailed,
};

struct AmbientOcclusionResources {
  rhi::Extent2D extent{};
  std::unique_ptr<rhi::ShadowMap> depth;
  std::unique_ptr<rhi::OffscreenTarget> halfImage;
  std::unique_ptr<rhi::OffscreenTarget> fullImage;
  std::unique_ptr<rhi::OffscreenTarget> historyImage;
  std::unique_ptr<rhi::RenderTarget> halfTarget;
  std::unique_ptr<rhi::RenderTarget> fullTarget;
  std::unique_ptr<rhi::RenderTarget> historyTarget;
  std::unique_ptr<rhi::Pipeline> deferredEvaluatePipeline;
  std::unique_ptr<rhi::Pipeline> deferredResolvePipeline;
  std::unique_ptr<rhi::Sampler> linearSampler;
  std::array<bool, 2> initialized{};
  std::uint32_t next = 0;
  std::uint32_t frameIndex = 0;
  bool valid = false;
  bool deferredFullRes = false;
  std::array<float, 16> previousClip{};
  std::uint64_t scene = 0;
  std::uint64_t cameraIdentity = 0;
  float lastRadius = 0.0f;
  float lastMaxRadiusPixels = 0.0f;
  std::array<std::unordered_map<const Material*, std::unique_ptr<rhi::Pipeline>>, 4> pipelines;
  std::uint64_t allocationBytes = 0;
  bool unavailable = false;

  void retire() {
    halfTarget.reset();
    fullTarget.reset();
    historyTarget.reset();
    *this = {};
  }
};

struct AmbientOcclusionDraws {
  std::vector<AmbientOcclusionReceiver> receivers;
  std::vector<std::uint32_t> depthCasters;
};

// Spec 0230 / ADR 0271: one depth-only alpha-tested Mask caster pipeline per unique (texture, sampler)
// so each Pipeline's VkDescriptorSet is written at most once per command buffer (Fatal VVL clean).
struct MaskShadowCasterKey {
  const rhi::SampledTexture* texture = nullptr;
  const rhi::Sampler* sampler = nullptr;
  friend bool operator==(const MaskShadowCasterKey&, const MaskShadowCasterKey&) = default;
};

struct MaskShadowCasterKeyHash {
  std::size_t operator()(const MaskShadowCasterKey& key) const noexcept {
    const auto h1 = std::hash<const void*>{}(key.texture);
    const auto h2 = std::hash<const void*>{}(key.sampler);
    return h1 ^ (h2 + 0x9e3779b97f4a7c15ULL + (h1 << 6) + (h1 >> 2));
  }
};

using MaskShadowCasterCache =
    std::unordered_map<MaskShadowCasterKey, std::unique_ptr<rhi::Pipeline>, MaskShadowCasterKeyHash>;

// Spec 0247 / ADR 0288 D5: per-(Material, pass-variant) cache key for lazily created instanced pipelines.
enum class InstancedPassVariant : std::uint8_t {
  Forward,
  ForwardLocalShadow,
  ForwardAo,
  ForwardAoLocalShadow,
  DeferredOpaqueRecords,
  DeferredPassthrough,
  DeferredPassthroughLocalShadow,
};

struct InstancedPipelineKey {
  const Material* material = nullptr;
  InstancedPassVariant variant = InstancedPassVariant::Forward;
  bool omitEnvironmentSpecular = false;
  friend bool operator==(const InstancedPipelineKey&, const InstancedPipelineKey&) = default;
};

struct InstancedPipelineKeyHash {
  std::size_t operator()(const InstancedPipelineKey& key) const noexcept {
    const auto h1 = std::hash<const void*>{}(key.material);
    const auto h2 = static_cast<std::size_t>(key.variant) | (key.omitEnvironmentSpecular ? std::size_t{16} : 0U);
    return h1 ^ (h2 + 0x9e3779b97f4a7c15ULL + (h1 << 6) + (h1 >> 2));
  }
};

using InstancedMaterialPipelineCache =
    std::unordered_map<InstancedPipelineKey, std::unique_ptr<rhi::Pipeline>, InstancedPipelineKeyHash>;

// Spec 0320 / ADR 0354: per-(Material, localShadow, omitEnvSpecular) cache for DeferredBlend WorldProbe GI pipelines.
struct BlendGiPipelineKey {
  const Material* material = nullptr;
  bool localShadow = false;
  bool omitEnvironmentSpecular = false;
  friend bool operator==(const BlendGiPipelineKey&, const BlendGiPipelineKey&) = default;
};

struct BlendGiPipelineKeyHash {
  std::size_t operator()(const BlendGiPipelineKey& key) const noexcept {
    const auto h1 = std::hash<const void*>{}(key.material);
    const auto h2 = (key.localShadow ? std::size_t{1} : 0U) | (key.omitEnvironmentSpecular ? std::size_t{2} : 0U);
    return h1 ^ (h2 + 0x9e3779b97f4a7c15ULL + (h1 << 6) + (h1 >> 2));
  }
};

using BlendGiPipelineCache =
    std::unordered_map<BlendGiPipelineKey, std::unique_ptr<rhi::Pipeline>, BlendGiPipelineKeyHash>;

struct DeferredGiResources {
  std::array<std::unique_ptr<rhi::HdrColorTarget>, 2> trace;
  std::array<bool, 2> initialized{};
  std::uint32_t next = 0;
  std::uint32_t frameIndex = 0;
  bool valid = false;
  std::array<float, 16> previousClip{};
  std::uint64_t scene = 0;
  std::uint64_t cameraIdentity = 0;
  std::unique_ptr<rhi::HdrColorTarget> composition;
  std::unique_ptr<rhi::Pipeline> tracePipeline;
  std::unique_ptr<rhi::Pipeline> compositionPipeline;
  std::unique_ptr<rhi::Sampler> linearSampler;
  std::uint64_t bytes = 0;
  std::string_view refusal;
};

enum class DeferredAoDepth { None, Main, Filtered };

struct DeferredAoDraws {
  std::vector<std::uint8_t> receivers;
  std::vector<std::uint32_t> depthCasters;
  DeferredAoDepth depthMode = DeferredAoDepth::None;
};

// Spec 0332 / ADR 0366: per-stride/mask/texture cache and RG16F target for selective DynamicMotionVectors.
struct MotionPipelineKey {
  std::uint32_t strideBytes = 0;
  std::uint32_t uvOffsetBytes = 0;
  bool skinned = false;
  bool alphaMask = false;
  const rhi::SampledTexture* texture = nullptr;
  const rhi::Sampler* sampler = nullptr;
  rhi::CullMode cullMode = rhi::CullMode::None;
  friend bool operator==(const MotionPipelineKey&, const MotionPipelineKey&) = default;
};

struct MotionPipelineKeyHash {
  std::size_t operator()(const MotionPipelineKey& k) const noexcept {
    std::size_t h = static_cast<std::size_t>(k.strideBytes) ^ (static_cast<std::size_t>(k.uvOffsetBytes) << 16U);
    h ^= (k.skinned ? 1U : 0U) | (k.alphaMask ? 2U : 0U) | (static_cast<std::size_t>(k.cullMode) << 2U);
    h ^= std::hash<const void*>{}(k.texture) + 0x9e3779b97f4a7c15ULL + (h << 6) + (h >> 2);
    h ^= std::hash<const void*>{}(k.sampler) + 0x9e3779b97f4a7c15ULL + (h << 6) + (h >> 2);
    return h;
  }
};

using MotionPipelineCache = std::unordered_map<MotionPipelineKey, std::unique_ptr<rhi::Pipeline>, MotionPipelineKeyHash>;

struct DeferredMotionResources {
  std::unique_ptr<rhi::HdrColorTarget> target;
  std::unique_ptr<rhi::Buffer> cameraUniform;
  MotionPipelineCache pipelines;
  std::vector<std::uint32_t> rigidVertSpirv;
  std::vector<std::uint32_t> rigidFragSpirv;
  std::vector<std::uint32_t> maskFragSpirv;
  std::vector<std::uint32_t> skinnedVertSpirv;
  std::uint64_t bytes = 0;
  bool shadersLoaded = false;

  [[nodiscard]] bool ready() const noexcept { return target != nullptr && cameraUniform != nullptr; }
  void retire() { *this = {}; }
};

struct DeferredTargets {
  std::array<std::unique_ptr<rhi::HdrColorTarget>, 3> records;
  std::unique_ptr<rhi::Texture> depth;
  std::unique_ptr<rhi::HdrColorTarget> blend;
  bool hasBlend = false;  // Spec 0330: blend HDR comes from TransientHdrPool when live.
  std::unique_ptr<rhi::Pipeline> resolve;
  std::unique_ptr<rhi::Pipeline> copy;
  std::unique_ptr<rhi::Sampler> sampler;
  AmbientOcclusionResources ao;
  DeferredGiResources gi;
  ProbeWorldGiResources probeWorld;
  SpecularGiResources specularGi;
  DeferredMotionResources motion;
  std::uint64_t imageBytes = 0;
  std::uint64_t depthBytes = 0;

  void retire() {
    ao.retire();
    probeWorld.retire();
    specularGi.retire();
    motion.retire();
    *this = {};
  }
};

struct DeferredKey {
  rhi::Extent2D extent{};
  std::uint64_t scene = 0;
  bool blend = false;
  unsigned lighting = 0;
  bool aoRequested = false;
  DeferredAoDepth aoDepth = DeferredAoDepth::None;
  bool temporal = false;
  bool dof = false;
  bool gi = false;
  DiffuseGiMode giMode = DiffuseGiMode::Legacy;
  SpecularGiMode specularGiMode = SpecularGiMode::Off;
  GiQualityTier giQualityTier = GiQualityTier::High;
  bool giSurfaceCache = false;
  std::uint32_t giRomaResolution = 0;
  std::uint32_t giFarFieldSlots = 0;
  std::string_view refusal;
  bool operator==(const DeferredKey&) const = default;
};

struct PlanarResources {
  std::unique_ptr<rhi::HdrColorTarget> color;
  std::unique_ptr<rhi::Texture> depth;
  std::unique_ptr<rhi::Sampler> sampler;
  std::unique_ptr<rhi::Buffer> reflectedCamera;
  std::unique_ptr<rhi::Buffer> receiverCamera;
  std::unique_ptr<rhi::Pipeline> receiverPipeline;
  std::unordered_map<const Material*, std::unique_ptr<rhi::Pipeline>> producerPipelines;
  std::vector<DrawItem> reflectedItems;
  const Material* receiverMaterial = nullptr;
  std::uint32_t binding = 0;
  std::uint64_t colorBytes = 0;
  std::uint64_t depthBytes = 0;
  std::uint64_t cameraBytes = 0;
  std::uint64_t receiverCameraBytes = 0;
  std::uint64_t preparationPeak = 0;
  rhi::Extent2D refusedExtent{};
  std::uint64_t refusedRoom = 0;
  std::string_view disposition;

  [[nodiscard]] std::uint64_t allocationBytes() const noexcept {
    return colorBytes + depthBytes + cameraBytes + receiverCameraBytes;
  }
};

struct DiffuseGiResources {
  struct MaterialPipelines {
    std::array<std::unique_ptr<rhi::Pipeline>, 8> pipelines;
    unsigned used = 0;
  };
  rhi::Extent2D extent{};
  std::array<std::unique_ptr<rhi::HdrColorTarget>, 4> images;
  std::unordered_map<const Material*, MaterialPipelines> materialPipelines;
  bool unavailable = false;
  std::uint64_t imageBytes = 0;
  std::uint64_t depthBytes = 0;
  std::string_view refusal;
};

struct TemporalResources {
  rhi::Extent2D extent{};
  std::array<std::unique_ptr<rhi::HdrColorTarget>, 2> history;
  std::unique_ptr<rhi::HdrColorTarget> composition;
  std::array<bool, 2> initialized{};
  std::array<float, 16> previousClip{};
  std::array<float, 16> previousView{};
  std::array<float, 16> previousWorld{};
  std::array<float, 16> previousProjection{};
  std::uint64_t cameraIdentity = 0;
  std::uint64_t scene = 0;
  std::uint64_t content = 0;
  std::uint32_t next = 0;
  std::uint32_t sample = 0;
  unsigned source = 0;
  bool valid = false;
  bool unavailable = false;
  bool diffuseGi = false;
  std::string_view refusal;
  std::uint64_t historyBytes = 0;
  std::uint64_t compositionBytes = 0;
  std::uint64_t depthBytes = 0;
  std::string_view aoDisposition;
};

struct DepthOfFieldResources {
  rhi::Extent2D extent{};
  std::unique_ptr<rhi::HdrColorTarget> color;
  std::unique_ptr<rhi::HdrColorTarget> continuation;
  bool unavailable = false;
  std::string_view refusal;
  std::uint64_t colorBytes = 0;
  std::uint64_t continuationBytes = 0;
  std::uint64_t depthBytes = 0;
};

struct LocalShadowReceiver {
  std::unique_ptr<rhi::Pipeline> pipeline;
  std::uint32_t binding = 0;
};
using LocalShadowReceivers = std::unordered_map<const Material*, LocalShadowReceiver>;

// Caller-owned per-view GPU attachments, histories, effect caches, and Deferred budget state.
// Move-only, frame-thread-only; caller must retire/destroy before SceneRenderPipeline and Device.
struct SceneRenderView {
  SceneRenderView() = default;
  ~SceneRenderView() { retire(); }
  SceneRenderView(const SceneRenderView&) = delete;
  SceneRenderView& operator=(const SceneRenderView&) = delete;
  SceneRenderView(SceneRenderView&&) noexcept = default;
  SceneRenderView& operator=(SceneRenderView&&) noexcept = default;

  std::unique_ptr<rhi::Texture> depthTexture;
  std::unique_ptr<rhi::HdrColorTarget> hdrColorTarget;
  std::optional<BloomTargets> bloomTargets;
  std::optional<rhi::Extent2D> lastSeenExtent;
  std::uint64_t ordinaryDepthBytes = 0;

  std::optional<DeferredKey> deferredKey;
  DeferredTargets deferredLive;
  DeferredAoDraws deferredAoDraws;
  BlendGiPipelineCache deferredBlendGiPipelines;
  std::vector<rhi::Pipeline*> deferredBlendGiDraws;
  // Spec 0345 / ADR 0379: Forward-path Near-only ProbeWorld GI resources & per-material pipeline cache (0 B when Off).
  ProbeWorldGiResources forwardProbeWorld;
  BlendGiPipelineCache forwardProbeGiPipelines;
  std::vector<rhi::Pipeline*> forwardProbeGiDraws;
  bool forwardProbeWorldAttempted = false;
  // Spec 0349 / ADR 0383: Froxel volumetric fog SSBOs & pipelines (0 B when disabled).
  VolumetricFogResources volumetricFog;
  std::vector<Material*> deferredLiveMaterials;
  std::uint64_t deferredLiveBytes = 0;
  std::uint64_t deferredFallbackDepthBytes = 0;
  bool deferredForwardReported = false;
  std::string_view liveAoDisposition;
  std::string_view liveTemporalDisposition;
  std::string_view liveDofDisposition;
  std::string_view liveGiDisposition;
  std::string_view livePlanarDisposition;

  PlanarResources planarResources;
  DiffuseGiResources diffuseGi;
  std::vector<rhi::Pipeline*> diffuseGiDraws;
  DepthOfFieldResources depthOfField;
  TemporalResources temporal;
  AmbientOcclusionResources ambientOcclusion;
  AmbientOcclusionDraws ambientOcclusionDraws;

  std::unique_ptr<rhi::ShadowMap> localShadowAtlas;
  LocalShadowReceivers localShadowReceivers;
  bool localShadowUnavailable = false;
  bool localShadowFailureLogged = false;

  std::unique_ptr<rhi::ShadowMap> directionalCascadeAtlas;
  std::uint32_t directionalCascadeTileSize = 0;
  MaskShadowCasterCache maskShadowCasters;
  std::vector<rhi::Pipeline*> maskShadowPipelinesByDrawItem;
  bool directionalCascadeUnavailable = false;

  // Spec 0247 / ADR 0288 D5: lazily allocated per-view instance transform buffer and instanced pipeline caches.
  std::unique_ptr<rhi::Buffer> instanceBuffer;
  std::uint32_t instanceCapacity = 0;
  InstancedMaterialPipelineCache instancedMaterialPipelines;
  std::vector<rhi::Pipeline*> instancedMainPipelinesByDrawItem;
  MaskShadowCasterCache instancedMaskShadowCasters;
  std::vector<rhi::Pipeline*> instancedMaskShadowPipelinesByDrawItem;
  struct BatchCountSlot {
    std::uint64_t key = 0;
    std::uint32_t count = 0;
    std::uint32_t stamp = 0;
  };
  std::vector<BatchCountSlot> instancingCountScratch;
  std::uint32_t instancingCountStamp = 0;

  // Spec 0251 / ADR 0291: lazily allocated per-view GPU skinning instance buffer (80 B/inst) & pipeline caches.
  std::unique_ptr<rhi::Buffer> skinnedInstanceBuffer;
  std::uint32_t skinnedInstanceCapacity = 0;
  InstancedMaterialPipelineCache skinnedMaterialPipelines;
  std::vector<rhi::Pipeline*> skinnedMainPipelinesByDrawItem;
  MaskShadowCasterCache skinnedMaskShadowCasters;
  std::vector<rhi::Pipeline*> skinnedMaskShadowPipelinesByDrawItem;
  // Spec 0330 / ADR 0364: extra full-res RGBA16F transient slot for Forward ping-pong aliasing.
  std::unique_ptr<rhi::HdrColorTarget> transientHdrExtra;
  // Spec 0332 / ADR 0366: per-view motion vector history tracker and per-frame dynamic draw scratch.
  MotionVectorTracker motionTracker;
  std::vector<MotionTrackedCandidate> motionCandidatesScratch;
  std::vector<DeferredMotionDrawItem> deferredMotionDraws;

  void retire() noexcept {
    bloomTargets.reset();
    planarResources = {};
    localShadowAtlas.reset();
    localShadowReceivers.clear();
    localShadowUnavailable = false;
    localShadowFailureLogged = false;
    directionalCascadeAtlas.reset();
    directionalCascadeTileSize = 0;
    maskShadowCasters.clear();
    maskShadowPipelinesByDrawItem.clear();
    directionalCascadeUnavailable = false;
    instanceBuffer.reset();
    instanceCapacity = 0;
    instancedMaterialPipelines.clear();
    instancedMainPipelinesByDrawItem.clear();
    instancedMaskShadowCasters.clear();
    instancedMaskShadowPipelinesByDrawItem.clear();
    instancingCountScratch.clear();
    instancingCountStamp = 0;
    skinnedInstanceBuffer.reset();
    skinnedInstanceCapacity = 0;
    skinnedMaterialPipelines.clear();
    skinnedMainPipelinesByDrawItem.clear();
    skinnedMaskShadowCasters.clear();
    skinnedMaskShadowPipelinesByDrawItem.clear();
    temporal = {};
    depthOfField = {};
    diffuseGi = {};
    diffuseGiDraws.clear();
    ambientOcclusion.retire();
    ambientOcclusionDraws = {};
    deferredLiveMaterials.clear();
    deferredBlendGiPipelines.clear();
    deferredBlendGiDraws.clear();
    forwardProbeWorld.retire();
    forwardProbeGiPipelines.clear();
    forwardProbeGiDraws.clear();
    forwardProbeWorldAttempted = false;
    volumetricFog.retire();
    motionTracker.reset();
    motionCandidatesScratch.clear();
    deferredMotionDraws.clear();
    deferredLive.retire();
    deferredAoDraws = {};
    deferredKey.reset();
    deferredLiveBytes = 0;
    deferredFallbackDepthBytes = 0;
    hdrColorTarget.reset();
    transientHdrExtra.reset();
    depthTexture.reset();
    lastSeenExtent.reset();
    ordinaryDepthBytes = 0;
  }

  [[nodiscard]] bool hasExtendedPeakResidency() const noexcept {
    return deferredLive.gi.bytes != 0 || deferredLive.probeWorld.bytes != 0 ||
           deferredLive.specularGi.bytes != 0 || diffuseGi.imageBytes != 0 ||
           planarResources.allocationBytes() != 0;
  }

  [[nodiscard]] std::uint64_t liveDeferredOccupiedBytes() const noexcept {
    const auto liveAoBytes = ambientOcclusion.halfImage ? ambientOcclusion.allocationBytes : 0;
    const auto liveForwardEffects = deferredLive.resolve
        ? 0
        : temporal.historyBytes + temporal.compositionBytes + deferredFallbackDepthBytes +
              depthOfField.colorBytes + depthOfField.continuationBytes + diffuseGi.imageBytes;
    return deferredLiveBytes + liveAoBytes + liveForwardEffects + planarResources.allocationBytes();
  }
};

struct LiveViewPrepareInput {
  rhi::Extent2D extent{};
  rhi::Format targetFormat = rhi::Format::Unknown;
  std::optional<RenderPath> renderPathRequest;
  ViewCameraState camera{};
  ViewEffectsSettings effects{};
  bool hasEnvironment = false;
  bool environmentUploadingThisFrame = false;
  bool hasDirectionalLight = false;
  std::optional<ViewLocalShadowLight> localShadowLight;
  const PlanarSurface* planarSurface = nullptr;
  // Spec 0335 / ADR 0369: optional water-only planar reflection request (ignored if planarSurface is active).
  const WaterPlanarRequest* waterPlanar = nullptr;
  const LodCameraParams* lodCamera = nullptr;
  std::span<DrawItem> drawItems;
  bool materialsAddedThisFrame = false;
  std::uint64_t sceneGeneration = 0;
  std::uint64_t cameraIdentity = 0;
  unsigned temporalSource = 0;
  std::uint64_t temporalContentDigest = 0;
  std::uint64_t temporalContentDigestFallback = 0;
  bool enableDeferredPath = true;
  bool allowPlanar = true;
  bool preserveSampleableDepth = false;
  const SceneSurfaceCacheUpload* diffuseGiSurfaceCache = nullptr;
  DiffuseGiLightingChange diffuseGiLightingChange = DiffuseGiLightingChange::None;
  // Spec 0342 / ADR 0376 D2: optional analytic rectangular Area Lights for Deferred GI + light_surfaces.
  std::span<const AreaLightGpu> diffuseGiAreaLights{};
  // Spec 0352 / ADR 0386: frame directional sun & sky SH irradiance for Far-Field macro bounce.
  FarFieldLightingInput diffuseGiFarFieldLighting{};
  // Spec 0278 / ADR 0315: true when the frame has visible VFX particles requiring a transparent continuation target.
  bool hasVfxParticles = false;
};

struct PreparedLiveView {
  bool deferredActive = false;
  bool localShadowActive = false;
  bool effectiveDiffuseGi = false;
  bool fatalMaterialRestoreFailure = false;
  bool shadowGradeFailed = false;

  ViewCameraState beautyCamera{};
  std::array<float, 2> jitter{};
  std::uint64_t sceneGeneration = 0;
  std::uint64_t cameraIdentity = 0;
  unsigned temporalSource = 0;
  std::uint64_t temporalContentDigest = 0;
  ViewCameraState unjitteredCamera{};

  std::optional<LocalShadowInput> localShadow;
  std::optional<AmbientOcclusionInput> ambientOcclusion;
  std::optional<TemporalAntialiasingInput> temporal;
  std::optional<ScreenSpaceDiffuseGiInput> diffuseGi;
  std::optional<DepthOfFieldInput> depthOfField;
  std::optional<PlanarView> planarView;
  std::optional<BloomInput> bloom;
  std::optional<ShadowGradeOutput> shadowGrade;
  std::optional<LookLutOutput> lookLut;
  std::optional<LensOutput> lens;
  std::optional<FilmicOutput> filmicOutput;
  rhi::Pipeline* lensOutputPipeline = nullptr;
  DeferredFrameConstants deferredConstants{};
  DeferredDiffuseGiConstants deferredGiConstants{};
  bool deferredHasGi = false;
  WorldProbeDebugMode probeWorldDebugMode = WorldProbeDebugMode::Final;
  bool deferredHasProbeWorldGi = false;
  bool forwardHasProbeWorldGi = false;
  SpecularGiDebugMode specularGiDebugMode = SpecularGiDebugMode::Final;
  SpecularComposePush deferredSpecularComposePush{};
  bool deferredHasSpecularGi = false;
  bool deferredHasMotionVectors = false;
  bool falseColorGiDebug = false;  // True when an active false-color GiDebugView bypasses scene EV/Bloom/LUT/fog.
  LiveViewGiStats giStats{};
  std::optional<VolumetricFogRenderInput> volumetricFog;
  std::optional<std::array<float, 16>> primaryFrustumClip;
};

struct LiveViewRecordBindings {
  rhi::Buffer& cameraUniformBuffer;
  rhi::Pipeline& outputTransformPipeline;
  std::span<const DrawItem> drawItems;
  std::span<const DrawItem> shadowCasterDrawItems;
  const EnvironmentLighting* environmentLighting = nullptr;
  const PlanarReflectionInput* planar = nullptr;
  const DeferredFrameInput* deferredOverride = nullptr;
  rhi::ResourceState finalColorState = rhi::ResourceState::PresentSource;
  float exposureCompensationEv = 0.0f;
  bool blackSkyBackground = false;
  bool opaqueOnly = false;
  std::optional<std::array<float, 16>> shadowFrustumClip = std::nullopt;
  const DirectionalShadowCascadeInput* directionalCascades = nullptr;
  // Spec 0251 / ADR 0291: optional caller-owned joint palette SSBO (BufferPurpose::Storage, 48 B/joint).
  rhi::Buffer* skinJointPaletteBuffer = nullptr;
  // Spec 0274 / ADR 0311: optional linear-HDR projected ground decals.
  const ProjectedDecalsInput* projectedDecals = nullptr;
  // Spec 0281 / ADR 0318: optional linear-HDR depth-absorbing water surfaces.
  const WaterSurfacesInput* waterSurfaces = nullptr;
  // Spec 0283 / ADR 0320: optional camera projection metrics & global bias for MeshLodGroup selection.
  std::optional<LodCameraParams> lodCamera = std::nullopt;
  // Spec 0287 / ADR 0324: optional hardware-instanced 3D VFX sprite particles.
  const VfxRenderInput* vfxParticles = nullptr;
  // Spec 0298 / ADR 0333 D3: optional global wind parameters for synchronized CSM shadow casters.
  std::optional<FrameWindParams> wind = std::nullopt;
  // Spec 0336 / ADR 0370: optional pre-resolve Deferred mesh-to-terrain base blend input.
  const DeferredTerrainBaseBlendInput* terrainBaseBlend = nullptr;
  // Spec 0341 / ADR 0375: optional GPU-instanced procedural foliage scatter input.
  const DeferredFoliageScatterInput* foliageScatter = nullptr;
  // Spec 0352 / ADR 0386: optional pre-resolve Deferred PBR G-Buffer decals input.
  const DeferredPbrDecalsInput* deferredPbrDecals = nullptr;
  // Spec 0356 / ADR 0390: true when Forward/Android should bind sky/procedural_sky instead of cubemap sky.
  bool useProceduralSky = false;
};

// Concrete, move-only, frame-thread-only rendering pipeline orchestrator (Spec 0196 / ADR 0237).
// Borrows rhi::Device&, depends ONLY on Core + RHI + RenderGraph.
// Never calls Device::submit(), Device::waitIdle(), or Presentation::present(), and never owns
// swapchain or offscreen output RenderTargets.
class SceneRenderPipeline {
 public:
  using BloomPipelineArray = std::array<std::unique_ptr<rhi::Pipeline>, kBloomPipelineCount>;

  [[nodiscard]] static Result<SceneRenderPipeline, SceneRenderPipelineError> create(
      rhi::Device& device, RenderPipelineShaderSet shaders, bool enableSky);

  SceneRenderPipeline(const SceneRenderPipeline&) = delete;
  SceneRenderPipeline& operator=(const SceneRenderPipeline&) = delete;
  SceneRenderPipeline(SceneRenderPipeline&&) noexcept = default;
  SceneRenderPipeline& operator=(SceneRenderPipeline&&) noexcept = default;
  ~SceneRenderPipeline() = default;

  [[nodiscard]] static bool isSrgbFormat(rhi::Format format) noexcept;
  [[nodiscard]] static rhi::VertexInputLayout withInstanceStream(const rhi::VertexInputLayout& base);
  [[nodiscard]] static rhi::VertexInputLayout withSkinnedInstanceStream(const rhi::VertexInputLayout& base);
  [[nodiscard]] std::optional<SkinningInput> prepareSkinning(SceneRenderView& view, const PreparedLiveView& prepared,
                                                             const LiveViewRecordBindings& bindings);
  [[nodiscard]] std::optional<InstancingInput> prepareInstancing(SceneRenderView& view,
                                                                 const PreparedLiveView& prepared,
                                                                 const LiveViewRecordBindings& bindings);
  [[nodiscard]] static std::string_view deferredRefusal(const ViewEffectsSettings& effects,
                                                        rhi::Extent2D extent) noexcept;
  [[nodiscard]] static bool supportsDeferredGi(std::span<const DrawItem> items) noexcept;
  [[nodiscard]] static std::string deferredMaterialShader(const Material& material, bool pointReceiver);
  [[nodiscard]] static std::string_view describeAo(bool requested, const AmbientOcclusionInput* input) noexcept;
  [[nodiscard]] static ScreenSpaceDiffuseGiConstants diffuseGiConstants(const ViewCameraState& camera,
                                                                        rhi::Extent2D extent) noexcept;
  [[nodiscard]] static DeferredDiffuseGiConstants deferredDiffuseGiConstants(
      const ViewCameraState& camera, rhi::Extent2D extent,
      const std::array<float, 16>& previousClipFromCurrentView, float exposureScale, std::uint32_t frameIndex,
      bool historyValid, bool colorHistoryValid) noexcept;
  static void reportRenderPath(std::string_view view, rhi::Extent2D extent, RenderPath request, bool deferred,
                               std::string_view reason, std::uint64_t bytes);
  static void reportPlanarPath(std::string_view view, bool deferred, bool active, const PlanarResources& resources,
                               std::uint64_t occupied);

  // Device-level shared pipeline resources.
  [[nodiscard]] rhi::Device& device() noexcept { return *device_; }
  [[nodiscard]] Renderer& renderer() noexcept { return renderer_; }
  [[nodiscard]] RenderPipelineShaderSet& shaders() noexcept { return shaders_; }
  [[nodiscard]] const RenderPipelineShaderSet& shaders() const noexcept { return shaders_; }

  [[nodiscard]] rhi::Buffer& fullscreenTriangleVertexBuffer() noexcept { return *fullscreenTriangleVertexBuffer_; }
  [[nodiscard]] rhi::Buffer& fullscreenTriangleIndexBuffer() noexcept { return *fullscreenTriangleIndexBuffer_; }
  [[nodiscard]] rhi::Sampler& outputTransformSampler() noexcept { return *outputTransformSampler_; }
  [[nodiscard]] rhi::ShadowMap& shadowMap() noexcept { return *shadowMap_; }
  [[nodiscard]] rhi::Sampler& shadowMapSampler() noexcept { return *shadowMapSampler_; }
  [[nodiscard]] rhi::Pipeline& shadowCastPipeline() noexcept { return *shadowCastPipeline_; }
  [[nodiscard]] rhi::Buffer& shadowLightSpaceBuffer() noexcept { return *shadowLightSpaceBuffer_; }
  [[nodiscard]] rhi::Pipeline* skyPipeline() noexcept { return skyPipeline_.get(); }
  [[nodiscard]] rhi::Pipeline* ensureProceduralSkyPipeline();
  [[nodiscard]] const BloomPipelineArray& bloomPipelines() const noexcept { return bloomPipelines_; }
  [[nodiscard]] bool hasBloomPipelines() const noexcept;
  [[nodiscard]] rhi::Pipeline* localShadowCaster() noexcept { return localShadowCaster_.get(); }
  [[nodiscard]] rhi::Pipeline* temporalResolvePipeline() noexcept { return temporalResolve_.get(); }
  [[nodiscard]] rhi::Pipeline* temporalCompositePipeline() noexcept { return temporalComposite_.get(); }
  [[nodiscard]] std::unique_ptr<rhi::Pipeline>& depthOfFieldGatherPipeline() noexcept { return depthOfFieldGather_; }
  [[nodiscard]] rhi::Pipeline* outputTransformPipelineFor(rhi::Format format) noexcept;
  void resetLocalShadowCaster() noexcept { localShadowCaster_.reset(); }

  // Format-dependent output transform candidate creation (caller swaps after submit() succeeds).
  [[nodiscard]] std::unique_ptr<rhi::Pipeline> createOutputTransformPipeline(rhi::Format format);
  void commitOutputTransformPipeline(rhi::Format format, std::unique_ptr<rhi::Pipeline> pipeline);
  [[nodiscard]] std::optional<ShadowGradeOutput> prepareShadowGradeOutput(rhi::Format format,
                                                                          const ViewShadowGradeSettings& grade,
                                                                          bool lensActive = false);
  [[nodiscard]] std::optional<LookLutOutput> prepareLookLutOutput(rhi::Format format,
                                                                  const rhi::SampledTexture& texture, float strength,
                                                                  bool shadowGradeActive, bool lensActive = false);
  [[nodiscard]] rhi::Pipeline* prepareLensOutputPipeline(rhi::Format format);
  [[nodiscard]] std::optional<FilmicOutput> prepareFilmicOutput(rhi::Format format,
                                                                const ViewColorGradingSettings& grading,
                                                                bool shadowGradeActive, bool lookLutActive,
                                                                bool lensActive = false);
  [[nodiscard]] std::optional<VolumetricFogRenderInput> prepareCaptureVolumetricFog(
      VolumetricFogResources& resources, rhi::Extent2D extent, const ViewVolumetricFogSettings& settings,
      const ViewCameraState& camera, bool hasShadowMap, bool hasLocalShadow, bool hasWorldProbe,
      bool blackSkyBackground, bool isolated = false);
  [[nodiscard]] std::optional<BloomPipelineArray> createBloomPipelinesFromBlobs(const ShaderPairBlob& downsample,
                                                                                const ShaderPairBlob& upsample,
                                                                                const ShaderPairBlob& composite,
                                                                                bool isolated = false);

  // Material variant pipeline synthesis (Forward / Deferred / Planar / SSGI).
  [[nodiscard]] std::unique_ptr<rhi::Pipeline> buildMaterialVariantPipeline(const Material& material,
                                                                            const MaterialVariantRequest& request,
                                                                            std::uint32_t& outBinding);

  // Per-view resize and attachment management.
  void ensureLiveAttachments(SceneRenderView& view, rhi::Extent2D extent, bool wantsBloom,
                             std::optional<RenderPath> renderPathRequest, bool enableDeferredPath);

  // Shared effect & Deferred preparation primitives (used by both live views and isolated captures).
  [[nodiscard]] std::unique_ptr<rhi::ShadowMap> createLocalShadowAtlas(std::string_view name);
  [[nodiscard]] bool ensureLocalShadowCaster();
  [[nodiscard]] std::pair<std::unique_ptr<rhi::ShadowMap>, std::uint32_t> createDirectionalCascadeAtlas(
      std::string_view name);
  [[nodiscard]] bool prepareDirectionalCascadePipelines(MaskShadowCasterCache& cache, std::span<const DrawItem> items,
                                                        std::vector<rhi::Pipeline*>& outMaskPipelines);
  [[nodiscard]] bool prepareLocalShadowPipelines(SceneRenderView& view, std::span<DrawItem> items,
                                                 const ViewLocalShadowLight& light,
                                                 LocalShadowReceivers* isolatedReceivers = nullptr,
                                                 bool isolatedCapture = false);
  [[nodiscard]] std::optional<LocalShadowInput> localShadowInput(const ViewLocalShadowLight& light,
                                                                 rhi::ShadowMap* atlas,
                                                                 std::span<const DrawItem> casters) const;
  void logLocalShadowFallback(SceneRenderView& view, std::uint64_t sceneGeneration);

  [[nodiscard]] std::string_view buildDeferredTargets(DeferredTargets& target, rhi::Extent2D extent, bool blend,
                                                      unsigned lighting, std::uint64_t room, bool isolated,
                                                      DeferredAoDepth ao, std::uint64_t ordinaryDepthBytes,
                                                      bool wantsMotion = false);
  [[nodiscard]] rhi::Pipeline* resolveDeferredMotionPipeline(DeferredMotionResources& motion, const DrawItem& item);
  [[nodiscard]] std::uint64_t prepareDeferredGi(DeferredGiResources& target, rhi::Extent2D extent, std::uint64_t room,
                                                bool ao, bool isolated);
  static void classifyDeferredAo(DeferredAoDraws& draws, std::span<const DrawItem> items, const ViewCameraState& camera,
                                 bool localShadow, rhi::Extent2D jitterExtent = {});
  [[nodiscard]] bool prepareDeferredLive(SceneRenderView& view, const ViewEffectsSettings& effects,
                                         rhi::Extent2D extent, std::span<const DrawItem> items, unsigned lighting,
                                         bool materialsAdded, bool missingLocalShadow, const ViewCameraState& camera,
                                         std::uint64_t sceneGeneration, bool& outFatalRestoreFailure,
                                         const SceneSurfaceCacheUpload* diffuseGiSurfaceCache = nullptr,
                                         bool hasVfxParticles = false);
  [[nodiscard]] bool restoreForwardMaterials(SceneRenderView& view);

  [[nodiscard]] std::string_view prepareAmbientOcclusionTargets(AmbientOcclusionResources& resources,
                                                                rhi::Extent2D extent, bool filteredDepth,
                                                                const std::uint64_t* room);
  [[nodiscard]] std::string_view prepareDeferredAmbientOcclusionTargets(AmbientOcclusionResources& resources,
                                                                        rhi::Extent2D extent, bool filteredDepth,
                                                                        bool isolated, const std::uint64_t* room);
  [[nodiscard]] AmbientOcclusionInput ambientOcclusionInput(
      AmbientOcclusionResources& resources, const ViewCameraState& camera, rhi::Extent2D extent,
      std::span<const AmbientOcclusionReceiver> receivers, std::span<const std::uint32_t> casters,
      const ViewAmbientOcclusionSettings& params = {},
      const std::array<float, 16>& previousClipFromCurrentView = {}, bool historyValid = false);
  [[nodiscard]] std::optional<AmbientOcclusionInput> prepareAmbientOcclusion(
      AmbientOcclusionResources& resources, AmbientOcclusionDraws& draws, std::span<const DrawItem> items,
      const ViewCameraState& camera, rhi::Extent2D extent, bool localShadow, bool isolated,
      const std::uint64_t* room = nullptr, const ViewAmbientOcclusionSettings& params = {});

  [[nodiscard]] bool prepareTemporalResources(TemporalResources& resources, std::unique_ptr<rhi::Texture>& depth,
                                              rhi::Extent2D extent, bool blend,
                                              rhi::AllocationLimit* allocation = nullptr);
  [[nodiscard]] TemporalAntialiasingInput temporalInput(TemporalResources& resources,
                                                        const ViewCameraState& camera,
                                                        float exposureScale = 1.0f) const;

  [[nodiscard]] std::optional<ScreenSpaceDiffuseGiInput> prepareDiffuseGi(
      DiffuseGiResources& resources, std::vector<rhi::Pipeline*>& draws, std::unique_ptr<rhi::Texture>& depth,
      std::span<const DrawItem> items, const ViewCameraState& camera, rhi::Extent2D extent,
      const AmbientOcclusionInput* ao, bool localShadow, bool temporal, bool isolated,
      rhi::AllocationLimit* allocation = nullptr, bool hasVfxParticles = false);

  [[nodiscard]] std::optional<DepthOfFieldInput> prepareDepthOfField(
      DepthOfFieldResources& resources, std::unique_ptr<rhi::Texture>& depth, rhi::Extent2D extent,
      const ViewDepthOfFieldSettings& lens, const ViewCameraState& camera, std::span<const DrawItem> items,
      bool existingBlendTarget, bool retainPreparedTargets = false, rhi::AllocationLimit* allocation = nullptr,
      bool hasVfxParticles = false);

  [[nodiscard]] std::optional<PlanarView> preparePlanarReflection(
      PlanarResources& resources, const PlanarSurface& surface, std::span<const DrawItem> items,
      const ViewCameraState& camera, rhi::Extent2D extent, bool isolated, bool capture = false,
      std::optional<std::uint64_t> allocationRoom = std::nullopt,
      const WaterPlanarRequest* waterPlanar = nullptr, const LodCameraParams* lodCamera = nullptr);
  [[nodiscard]] static PlanarReflectionInput buildPlanarReflectionInput(PlanarResources& resources) noexcept;

  // High-level live frame orchestration.
  [[nodiscard]] PreparedLiveView prepareLiveView(SceneRenderView& view, const LiveViewPrepareInput& input);
  [[nodiscard]] FrameEndStates recordLiveView(SceneRenderView& view, const PreparedLiveView& prepared,
                                              rhi::CommandList& commandList, rhi::RenderTarget& colorTarget,
                                              const LiveViewRecordBindings& bindings);
  void commitLiveView(SceneRenderView& view, const PreparedLiveView& prepared, bool submitSucceeded) noexcept;

  // Scene reload and teardown helpers (caller must have already waited for GPU idle).
  [[nodiscard]] bool resetViewForSceneReload(SceneRenderView& view, bool hasLocalShadowLight,
                                             std::optional<BloomTargets> newBloomTargets, bool wantsBloom,
                                             bool keepDirectionalCascades = false);
  void retireView(SceneRenderView& view) noexcept { view.retire(); }
  void shutdown() noexcept;

 private:
  SceneRenderPipeline(rhi::Device& device, RenderPipelineShaderSet shaders) noexcept;

  [[nodiscard]] std::unique_ptr<rhi::Pipeline> createFullscreenHdrPipeline(
      std::string_view shaderId, std::string_view name, std::uint32_t textureCount, std::uint32_t pushBytes,
      bool depthAttachment, std::span<const rhi::SpecializationConstant> fragmentSpecConstants = {});
  [[nodiscard]] const std::vector<std::uint32_t>* loadInstancedVertexSpirv(std::string_view shaderId,
                                                                           std::vector<std::uint32_t>& cache,
                                                                           bool& attempted);
  [[nodiscard]] std::unique_ptr<rhi::Pipeline> buildInstancedMaterialPipeline(const Material& material,
                                                                              InstancedPassVariant variant,
                                                                              bool omitEnvironmentSpecular,
                                                                              bool skinned = false);
  [[nodiscard]] rhi::Pipeline* ensureInstancedShadowCastPipeline();
  [[nodiscard]] rhi::Pipeline* ensureInstancedCascadeOpaquePipeline();
  [[nodiscard]] rhi::Pipeline* ensureInstancedMaskShadowPipeline(MaskShadowCasterCache& cache,
                                                                 const Material& material, bool skinned = false);
  [[nodiscard]] rhi::Pipeline* ensureSkinnedShadowCastPipeline();
  [[nodiscard]] rhi::Pipeline* ensureSkinnedCascadeOpaquePipeline();

  rhi::Device* device_ = nullptr;  // borrowed, never owned
  RenderPipelineShaderSet shaders_;
  Renderer renderer_;

  std::unique_ptr<rhi::Buffer> fullscreenTriangleVertexBuffer_;
  std::unique_ptr<rhi::Buffer> fullscreenTriangleIndexBuffer_;
  std::unique_ptr<rhi::Sampler> outputTransformSampler_;
  std::unique_ptr<rhi::Pipeline> outputTransformUnormPipeline_;
  std::unique_ptr<rhi::Pipeline> outputTransformSrgbPipeline_;
  std::map<rhi::Format, std::unique_ptr<rhi::Pipeline>> outputTransformLensPipelines_;
  std::map<std::pair<rhi::Format, bool>, std::unique_ptr<rhi::Pipeline>> shadowGradePipelines_;
  std::map<std::tuple<rhi::Format, bool, bool>, std::unique_ptr<rhi::Pipeline>> lookLutPipelines_;
  std::map<std::tuple<rhi::Format, std::uint32_t, bool, bool, bool>, std::unique_ptr<rhi::Pipeline>>
      filmicOutputPipelines_;

  std::unique_ptr<rhi::Pipeline> skyPipeline_;
  std::unique_ptr<rhi::Pipeline> proceduralSkyPipeline_;
  bool proceduralSkyAttempted_ = false;
  std::unique_ptr<rhi::ShadowMap> shadowMap_;
  std::unique_ptr<rhi::Sampler> shadowMapSampler_;
  std::unique_ptr<rhi::Pipeline> shadowCastPipeline_;
  std::unique_ptr<rhi::Buffer> shadowLightSpaceBuffer_;
  BloomPipelineArray bloomPipelines_;

  std::unique_ptr<rhi::Pipeline> localShadowCaster_;
  std::vector<std::uint32_t> maskShadowVertexSpirv_;
  std::vector<std::uint32_t> maskShadowFragmentSpirv_;
  std::unique_ptr<rhi::Pipeline> ambientOcclusionDepthPipeline_;
  std::array<std::unique_ptr<rhi::Pipeline>, 2> ambientOcclusionPipelines_;
  std::unique_ptr<rhi::Pipeline> temporalResolve_;
  std::unique_ptr<rhi::Pipeline> temporalComposite_;
  std::unique_ptr<rhi::Sampler> temporalLinear_;
  std::unique_ptr<rhi::Pipeline> depthOfFieldGather_;
  std::unique_ptr<rhi::Pipeline> diffuseGiTrace_;
  std::array<std::unique_ptr<rhi::Pipeline>, 2> diffuseGiComposition_;
  std::unique_ptr<rhi::Pipeline> diffuseGiSky_;

  // Spec 0247 / ADR 0288 D5: lazily loaded instanced vertex SPIR-V blobs and shared shadow pipelines.
  std::vector<std::uint32_t> instancedMinimalMeshVertSpirv_;
  std::vector<std::uint32_t> instancedUnlitTexturedVertSpirv_;
  std::vector<std::uint32_t> instancedLitPbrVertSpirv_;
  std::vector<std::uint32_t> instancedLitPbrNormalMapVertSpirv_;
  std::vector<std::uint32_t> instancedShadowCastVertSpirv_;
  std::vector<std::uint32_t> instancedShadowCastClipVertSpirv_;
  std::vector<std::uint32_t> instancedShadowCastMaskVertSpirv_;
  std::array<bool, 7> instancedVertLoadAttempted_{};
  std::unique_ptr<rhi::Pipeline> instancedShadowCastPipeline_;
  std::unique_ptr<rhi::Pipeline> instancedCascadeOpaquePipeline_;
  bool instancedShadowCastAttempted_ = false;
  bool instancedCascadeOpaqueAttempted_ = false;

  // Spec 0251 / ADR 0291: lazily loaded GPU-skinned vertex SPIR-V blobs and shared shadow pipelines.
  std::vector<std::uint32_t> skinnedMinimalMeshVertSpirv_;
  std::vector<std::uint32_t> skinnedUnlitTexturedVertSpirv_;
  std::vector<std::uint32_t> skinnedLitPbrVertSpirv_;
  std::vector<std::uint32_t> skinnedLitPbrNormalMapVertSpirv_;
  std::vector<std::uint32_t> skinnedShadowCastVertSpirv_;
  std::vector<std::uint32_t> skinnedShadowCastClipVertSpirv_;
  std::vector<std::uint32_t> skinnedShadowCastMaskVertSpirv_;
  std::array<bool, 7> skinnedVertLoadAttempted_{};
  std::unique_ptr<rhi::Pipeline> skinnedShadowCastPipeline_;
  std::unique_ptr<rhi::Pipeline> skinnedCascadeOpaquePipeline_;
  bool skinnedShadowCastAttempted_ = false;
  bool skinnedCascadeOpaqueAttempted_ = false;
};

}  // namespace atlantis::renderer
