#pragma once

#include <array>
#include <optional>
#include <span>

#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/bloom.h>
#include <atlantis/renderer/deferred_frame.h>
#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/environment_lighting.h>
#include <atlantis/renderer/projected_decals.h>
#include <atlantis/renderer/vfx_particles.h>
#include <atlantis/renderer/volumetric_fog.h>
#include <atlantis/renderer/ui_overlay.h>
#include <atlantis/renderer/viewport_overlay.h>
#include <atlantis/renderer/water_surfaces.h>
#include <atlantis/rhi/buffer.h>
#include <atlantis/rhi/command_list.h>
#include <atlantis/rhi/hdr_color_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/render_target.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/shadow_map.h>
#include <atlantis/rhi/texture.h>

namespace atlantis::renderer {

// Spec 0198 / ADR 0239 D1: per-frame primary and directional-shadow visibility counts
// reported by Renderer::drawFrame().
struct FrameDrawStats {
  std::uint32_t primaryDrawn = 0;
  std::uint32_t primaryCulled = 0;
  std::uint32_t shadowCasterDrawn = 0;
  std::uint32_t shadowCasterCulled = 0;
  // Spec 0247 / ADR 0288 D4: actual GPU draw calls submitted (<= primaryDrawn / shadowCasterDrawn when instanced).
  std::uint32_t mainPassDrawCalls = 0;
  std::uint32_t shadowPassDrawCalls = 0;
  // Spec 0283 / ADR 0320: per-LOD draw counts and screen-coverage cull count for MeshLodGroup items.
  std::array<std::uint32_t, kMaxMeshLodLevels> primaryLodCounts{};
  std::uint32_t primaryLodCulled = 0;
};

// Plan 0066 P3 (ADR-0133 D3, extending ADR-0022): the states drawFrame() left
// its colour target and its depth Texture in, as its execute() reported them.
// A later graph that continues either (the Viewport overlay) binds it with
// these as its incoming states, never with literal ones.
struct FrameEndStates {
  atlantis::rhi::ResourceState color = atlantis::rhi::ResourceState::Undefined;
  atlantis::rhi::ResourceState depth = atlantis::rhi::ResourceState::Undefined;
  FrameDrawStats stats{};
  atlantis::rhi::HdrColorTarget* finalHdrColor = nullptr;  // Physical HDR image sampled by output_transform (Spec 0330).
};

inline constexpr std::uint32_t kLocalShadowTileSize = 512;
inline constexpr rhi::Extent2D kLocalShadowExtent{3 * kLocalShadowTileSize, 2 * kLocalShadowTileSize};

struct AmbientOcclusionReceiver {
  rhi::Pipeline* pipeline = nullptr;
  std::uint32_t binding = 0;
};

struct AmbientOcclusionConstants {
  std::array<float, 4> projection;
  std::array<std::uint32_t, 2> extent;
  std::array<float, 2> projectionOffset{};
};
static_assert(sizeof(AmbientOcclusionConstants) == 32);

struct AmbientOcclusionPassConstants {
  AmbientOcclusionConstants base;
  float worldRadius = 2.5f;
  float intensity = 1.0f;
  float maxRadiusPixels = 80.0f;
  float padding = 0.0f;
};
static_assert(sizeof(AmbientOcclusionPassConstants) == 48);

struct DeferredAmbientOcclusionConstants {
  std::array<float, 16> previousClipFromCurrentView{};
  std::array<float, 4> projection{};
  std::array<std::uint32_t, 2> extent{};
  std::array<float, 2> projectionOffset{};
  float worldRadius = 2.5f;
  float intensity = 1.0f;
  float maxRadiusPixels = 80.0f;
  std::uint32_t frameIndex = 0;
  std::uint32_t historyValid = 0;
  std::uint32_t useGbufferNormal = 1;
  std::uint32_t motionValid = 0;
  std::uint32_t padding = 0;
};
static_assert(sizeof(DeferredAmbientOcclusionConstants) == 128);

struct AmbientOcclusionInput {
  // A null filtered depth selects the frame's sampleable main depth.
  rhi::ShadowMap* depth;
  rhi::RenderTarget& halfVisibility;
  rhi::RenderTarget& visibility;
  rhi::Pipeline* cameraDepth;
  rhi::Pipeline& evaluate;
  rhi::Pipeline& resolve;
  rhi::Sampler& sampler;
  AmbientOcclusionPassConstants constants;
  std::span<const AmbientOcclusionReceiver> receivers;
  std::span<const std::uint32_t> depthCasters;
  bool deferredFullRes = false;
  rhi::RenderTarget* previousVisibility = nullptr;
  rhi::Sampler* linearSampler = nullptr;
  rhi::ResourceState visibilityIncoming = rhi::ResourceState::Undefined;
  DeferredAmbientOcclusionConstants deferredConstants{};
};

struct TemporalResolveConstants {
  std::array<float, 16> previousClipFromCurrentView;
  std::array<float, 4> projection;
  std::array<float, 2> projectionOffset;
  std::array<float, 2> inverseExtent;
  std::uint32_t historyValid;
  float exposureScale = 1.0f;
  std::uint32_t motionValid = 0;
  std::uint32_t padding = 0;
};
static_assert(sizeof(TemporalResolveConstants) == 112);

struct TemporalAntialiasingInput {
  rhi::HdrColorTarget* previous;
  rhi::HdrColorTarget& next;
  rhi::HdrColorTarget* composition;
  rhi::Pipeline& resolve;
  rhi::Pipeline& composite;
  rhi::Sampler& point;
  rhi::Sampler& linear;
  rhi::ResourceState nextIncoming;
  TemporalResolveConstants constants;
};

struct ScreenSpaceDiffuseGiConstants {
  AmbientOcclusionConstants projection;
  std::array<float, 4> viewDown;
};
static_assert(sizeof(ScreenSpaceDiffuseGiConstants) == 48);

struct ScreenSpaceDiffuseGiInput {
  rhi::HdrColorTarget& response;
  rhi::HdrColorTarget& fallback;
  rhi::HdrColorTarget& trace;
  rhi::HdrColorTarget& composition;
  rhi::Pipeline& tracePipeline;
  rhi::Pipeline& compositionPipeline;
  rhi::Pipeline* skyPipeline;
  rhi::Sampler& sampler;
  std::span<rhi::Pipeline* const> materialPipelines;
  ScreenSpaceDiffuseGiConstants constants;
  bool blendAfterComposition;
};

struct DepthOfFieldConstants {
  std::array<float, 2> inverseExtent;
  std::array<float, 2> depthProjection;
  float inverseFocusDistance;
  float inverseFarTransition;
  float farBlurRadius;
  float unused = 0.0f;
  std::array<float, 4> padding{};
};
static_assert(sizeof(DepthOfFieldConstants) == 48);

// Borrowed for one frame. The optional continuation is used when TAA does
// not already supply late Blend storage. Main depth must be sampleable.
struct DepthOfFieldInput {
  rhi::HdrColorTarget& color;
  rhi::Pipeline& gather;
  rhi::Sampler& point;
  DepthOfFieldConstants constants;
  rhi::HdrColorTarget* continuation = nullptr;
  rhi::Pipeline* copy = nullptr;
};

struct LookLutOutput {
  rhi::Pipeline& pipeline;
  rhi::SampledTexture& texture;
  float strength;
};

struct LensOutput {
  float vignetteIntensity = 0.0f;
  float vignetteSmoothness = 0.2f;
  float vignetteRoundness = 1.0f;
  bool vignetteRounded = false;
  float chromaticAberrationIntensity = 0.0f;
  [[nodiscard]] bool active() const noexcept {
    return vignetteIntensity > 0.0f || chromaticAberrationIntensity > 0.0f;
  }
};

struct ShadowGradeOutput {
  rhi::Pipeline* pipeline;
  float strength;
  float lower;
  float upper;
};

// Spec 0342 / ADR 0376: Opt-in filmic tone mapping and analytical color grading in output_transform.
enum class ToneMapOperator : std::uint32_t {
  Reinhard = 0,
  AcesFitted = 1,
  AgX = 2,
};

struct FilmicOutput {
  rhi::Pipeline& pipeline;
  float exposureBiasEv = 0.0f;
  float contrast = 1.0f;
  float saturation = 1.0f;
  float temperature = 0.0f;
  float tint = 0.0f;
  float agxPunchy = 0.0f;
  std::array<float, 3> liftRgb{0.0f, 0.0f, 0.0f};
  std::array<float, 3> gammaRgb{1.0f, 1.0f, 1.0f};
  std::array<float, 3> gainRgb{1.0f, 1.0f, 1.0f};
};

struct LocalShadowInput {
  rhi::ShadowMap& atlas;
  rhi::Sampler& sampler;
  rhi::Pipeline& casterPipeline;
  std::array<float, 3> position;
  float range;
  std::span<const DrawItem> casters;
};

// Spec 0230 / ADR 0271: 4-cascade directional shadow 2x2 atlas and alpha-tested Mask caster inputs.
struct DirectionalShadowCascadeInput {
  rhi::ShadowMap& atlas;
  rhi::Pipeline& opaquePipeline;
  std::array<std::array<float, 16>, 4> cascadeViewProjections{};
  std::uint32_t tileSize = 2048;
  // Parallel to FrameRenderParams::shadowCasterDrawItems: non-null for textured Mask casters.
  std::span<rhi::Pipeline* const> maskPipelinesByDrawItem{};
};

struct PlanarReflectionInput {
  rhi::HdrColorTarget& color;
  rhi::Texture& depth;
  rhi::Buffer& reflectedCamera;
  rhi::Buffer& receiverCamera;
  // Null when driven solely by water surfaces (Spec 0332 / ADR 0366); non-null for mesh mirror receivers.
  rhi::Pipeline* receiverPipeline = nullptr;
  rhi::Sampler& sampler;
  std::uint32_t textureBinding = 0;
  std::span<const DrawItem> reflectedItems;
};

// Spec 0247 / ADR 0288: optional per-frame static-mesh hardware instancing bindings.
// Borrowed for a single Renderer::drawFrame() call; nullptr executes the single-draw path.
struct InstancingInput {
  // Caller-owned BufferPurpose::Vertex host-visible buffer receiving 64-byte column-major matrices.
  rhi::Buffer* instanceBuffer = nullptr;
  // Capacity in 64-byte matrix slots (maxInstances * 64 <= instanceBuffer->sizeBytes()).
  std::uint32_t maxInstances = 0;
  // Parallel to FrameRenderParams::drawItems (empty or drawItems.size()):
  // non-null selects the instanced Pipeline matching the item's effective main/deferred pass pipeline.
  std::span<rhi::Pipeline* const> mainPipelinesByDrawItem{};
  // Optional instanced single-map directional shadow caster pipeline.
  rhi::Pipeline* shadowCastPipeline = nullptr;
  // Optional instanced 4-cascade CSM opaque shadow caster pipeline (64 B viewProjection push constant).
  rhi::Pipeline* cascadeOpaquePipeline = nullptr;
  // Parallel to FrameRenderParams::shadowCasterDrawItems: non-null selects instanced CSM Mask pipeline.
  std::span<rhi::Pipeline* const> cascadeMaskPipelinesByDrawItem{};
};

// Spec 0251 / ADR 0291 D1: 80-byte per-instance record for GPU-skinned draws (binding 1, locations 4..8).
struct SkinningInstanceRecord {
  std::array<float, 16> objectToWorld{};
  std::uint32_t jointBase = 0;
  std::array<std::uint32_t, 3> reserved{};
};
static_assert(sizeof(SkinningInstanceRecord) == 80);

// Spec 0251 / ADR 0291: optional per-frame GPU skeletal skinning bindings.
// Borrowed for a single Renderer::drawFrame() call; nullptr leaves skinned items on the bind-pose static path.
struct SkinningInput {
  // Caller-owned BufferPurpose::Vertex host-visible buffer receiving 80-byte SkinningInstanceRecord entries.
  rhi::Buffer* instanceBuffer = nullptr;
  // Capacity in 80-byte records (maxInstances * 80 <= instanceBuffer->sizeBytes()).
  std::uint32_t maxInstances = 0;
  // Caller-owned BufferPurpose::Storage host-visible buffer holding 48-byte SkinMatrix3x4 rows (set 0, binding 9).
  rhi::Buffer* jointPaletteBuffer = nullptr;
  // Parallel to FrameRenderParams::drawItems (empty or drawItems.size()).
  std::span<rhi::Pipeline* const> mainPipelinesByDrawItem{};
  // Optional GPU-skinned single-map directional shadow caster pipeline.
  rhi::Pipeline* shadowCastPipeline = nullptr;
  // Optional GPU-skinned 4-cascade CSM opaque shadow caster pipeline (64 B viewProjection push constant).
  rhi::Pipeline* cascadeOpaquePipeline = nullptr;
  // Parallel to FrameRenderParams::shadowCasterDrawItems: non-null selects GPU-skinned CSM Mask pipeline.
  std::span<rhi::Pipeline* const> cascadeMaskPipelinesByDrawItem{};
};

// Spec 0289 / ADR 0326 D3: per-frame global vegetation wind parameters forwarded to instanced CSM shadow casters.
struct FrameWindParams {
  std::array<float, 4> directionStrengthTime{1.0f, 0.0f, 0.0f, 0.0f};  // {dirX, dirZ, strength, timeSeconds}
  std::array<float, 4> params{1.0f, 0.25f, 0.15f, 1.0f};               // {gustFreq, gustSpatial, flutter, heightScale}
  [[nodiscard]] bool active() const noexcept { return directionStrengthTime[2] > 0.0f; }
};

// Spec 0196 / ADR 0237 D2: typed per-frame parameter bundle for Renderer::drawFrame().
// All pointers and references are non-owning borrows valid for the single drawFrame() call.
struct FrameRenderParams {
  atlantis::rhi::RenderTarget& colorTarget;
  atlantis::rhi::Texture& depthTarget;
  atlantis::rhi::Buffer& cameraUniformBuffer;
  std::span<const DrawItem> drawItems;
  atlantis::rhi::ResourceState finalColorState;
  atlantis::rhi::HdrColorTarget& hdrColorTarget;
  atlantis::rhi::Buffer& fullscreenTriangleVertexBuffer;
  atlantis::rhi::Buffer& fullscreenTriangleIndexBuffer;
  atlantis::rhi::Pipeline& outputTransformPipeline;
  atlantis::rhi::Sampler& outputTransformSampler;
  float outputTransformExposureCompensationEv = 0.0f;
  const EnvironmentLighting* environmentLighting = nullptr;
  atlantis::rhi::Pipeline* skyPipeline = nullptr;
  atlantis::rhi::ShadowMap& shadowMap;
  atlantis::rhi::Sampler& shadowMapSampler;
  atlantis::rhi::Pipeline& shadowCastPipeline;
  atlantis::rhi::Buffer& shadowLightSpaceBuffer;
  std::span<const DrawItem> shadowCasterDrawItems;
  std::optional<std::array<float, 3>> cameraWorldPosition = std::nullopt;
  const BloomInput* bloom = nullptr;
  const LocalShadowInput* localShadow = nullptr;
  const PlanarReflectionInput* planar = nullptr;
  const ShadowGradeOutput* shadowGrade = nullptr;
  const AmbientOcclusionInput* ambientOcclusion = nullptr;
  const TemporalAntialiasingInput* temporal = nullptr;
  const ScreenSpaceDiffuseGiInput* diffuseGi = nullptr;
  const LookLutOutput* lookLut = nullptr;
  const DepthOfFieldInput* depthOfField = nullptr;
  const DeferredFrameInput* deferred = nullptr;
  const LensOutput* lens = nullptr;
  // ADR 0234. Only the primary clear/sky changes. Preserve lighting and secondary views.
  bool blackSkyBackground = false;
  // Opaque-only Forward draw (used by the ADR 0222 opaque probe comparison).
  bool opaqueOnly = false;
  // Spec 0198 / ADR 0239 D1: optional column-major world-to-clip matrices (Vulkan [0, 1] Z)
  // for conservative primary-view and directional-shadow frustum culling. Omitting either
  // preserves unculled submission for legacy callers.
  std::optional<std::array<float, 16>> primaryFrustumClip = std::nullopt;
  std::optional<std::array<float, 16>> shadowFrustumClip = std::nullopt;
  // Spec 0230 / ADR 0271: when non-null, renders 4 cascades into directionalCascades->atlas
  // instead of the legacy single shadowMap/shadowCastPipeline pass.
  const DirectionalShadowCascadeInput* directionalCascades = nullptr;
  // Spec 0247 / ADR 0288: optional hardware instancing stream and pre-selected instanced pipelines.
  const InstancingInput* instancing = nullptr;
  // Spec 0251 / ADR 0291: optional GPU skeletal skinning stream, joint palette SSBO, and skinned pipelines.
  const SkinningInput* skinning = nullptr;
  // Spec 0274 / ADR 0311: optional linear-HDR depth-projected ground decals (post-opaque, pre-transparent).
  const ProjectedDecalsInput* projectedDecals = nullptr;
  // Spec 0281 / ADR 0318: optional linear-HDR depth-absorbing water surfaces (post-decal, pre-transparent).
  const WaterSurfacesInput* waterSurfaces = nullptr;
  // Spec 0283 / ADR 0320: optional camera projection metrics & global bias for MeshLodGroup selection.
  std::optional<LodCameraParams> lodCamera = std::nullopt;
  // Spec 0287 / ADR 0324: optional hardware-instanced 3D VFX sprite particles (merged into transparent pass).
  const VfxRenderInput* vfxParticles = nullptr;
  // Spec 0298 / ADR 0333 D3: optional global wind parameters for synchronized CSM shadow casters.
  std::optional<FrameWindParams> wind = std::nullopt;
  // Spec 0330 / ADR 0364: optional full-res RGBA16F transient HDR target pool for RenderGraph aliasing.
  std::span<atlantis::rhi::HdrColorTarget* const> transientHdrPool{};
  // Spec 0341 / ADR 0375: optional GPU-instanced procedural foliage scatter (Deferred + Forward).
  const DeferredFoliageScatterInput* foliageScatter = nullptr;
  // Spec 0343 / ADR 0377: optional filmic tone mapping & analytical color grading output transform.
  const FilmicOutput* filmicOutput = nullptr;
  // Spec 0345 / ADR 0379: optional Forward-path Near-only ProbeWorld GI (mobile & Forward Low).
  const DeferredProbeWorldGiInput* forwardProbeWorldGi = nullptr;
  std::span<rhi::Pipeline* const> forwardProbeGiPipelines{};
  // Spec 0349 / ADR 0383: optional Froxel volumetric fog & light beams (Deferred + Forward, 0 B when null).
  const VolumetricFogRenderInput* volumetricFog = nullptr;
  // Spec 0356 / ADR 0390: optional Forward/Android procedural physical sky pipeline (0 texture bindings).
  atlantis::rhi::Pipeline* proceduralSkyPipeline = nullptr;
};

[[nodiscard]] bool intersectsPointLightRange(const DrawItem& item, const std::array<float, 3>& position,
                                             float range);

// Stateless orchestrator (ADR-0022): retains no GPU resource, no
// frame-to-frame state, across calls. Depends only on RHI, RenderGraph,
// Core -- never Platform, Vulkan Backend, or any Vk* type. Not internally
// thread-safe; caller-thread-only (ADR-0004).
//
// Deliberately copyable and movable, unlike RenderGraphBuilder
// (Spec 0005/ADR-0017's non-copyable/non-movable builder) -- that
// restriction exists specifically because RenderGraphBuilder vends
// PassHandle/ResourceHandle values whose provenance is tied to the
// builder's own stable address. Renderer has no handles, no vended
// identity, and no member state of any kind, so every special member is
// left at its trivial compiler-generated default.
class Renderer {
 public:
  Renderer() = default;

  // Builds, compiles, and executes one RenderGraph draw pass into
  // commandList -- never calls Device::submit()/Presentation::present()
  // itself (ADR-0022). colorTarget/depthTarget/cameraUniformBuffer are
  // borrowed references the caller already owns and (for
  // cameraUniformBuffer) has already written this frame's view/
  // projection matrices into -- Renderer never touches raw camera math,
  // only binds the Buffer it is handed. drawItems is an ordinary
  // caller-supplied span, iterated once, retained nowhere.
  //
  // finalColorState: required, backend-agnostic (Spec 0010/ADR-0022
  // Accepted Amendment) -- the state colorTarget must be left in when
  // this call returns. Passed through unmodified as the output-
  // transform pass's own trailing-transition target; Renderer does not
  // interpret, validate, or branch on this value, and gains no
  // knowledge of why the caller chose it. A windowed caller supplies
  // atlantis::rhi::ResourceState::PresentSource; a headless caller
  // supplies atlantis::rhi::ResourceState::TransferSource directly.
  //
  // Plan 0024 Milestone 5 (ADR-0068 D-1/D-3): five new, all-borrowed
  // parameters -- Renderer stays a stateless orchestrator, owning none
  // of them. hdrColorTarget is the scene-referred linear HDR
  // intermediate the geometry pass now writes into instead of
  // colorTarget directly. fullscreenTriangleVertexBuffer/
  // ...IndexBuffer are the output-transform pass's own fixed, 3-vertex/
  // 3-index geometry (never scene content). outputTransformPipeline/
  // ...Sampler are whichever of the two closed *_Unorm/*_Srgb variants
  // the caller has already selected to match colorTarget's own real
  // format class (ADR-0068 D-6) -- Renderer performs no such
  // classification itself and holds no format-dependent state; it
  // draws whatever Pipeline it is handed, identically either way.
  // Still exactly one CommandList, one RenderGraphBuilder::compile()/
  // render_graph::execute() call pair -- Renderer still never calls
  // Device::submit()/Presentation::present() itself.
  // environmentLighting is a nullable, frame-scoped borrowed view.
  // MaterialEnvironmentBinding::None never reads it; Ibl requires it
  // and binds the cubemap/LUT at slots 2/3.
  //
  // Plan 0026 Milestone 2 (ADR-0071): skyPipeline is a nullable, caller-
  // owned borrowed Pipeline. When non-null, it must be paired with a
  // non-null environmentLighting (ATLANTIS_CHECK_MSG otherwise) -- the
  // sky reuses environmentLighting's own prefilteredEnvironment/
  // environmentSampler and the existing fullscreenTriangleVertexBuffer/
  // ...IndexBuffer above, needing no further caller-owned resource.
  // Per ADR-0071's own Proposed Correction, the sky draw is issued
  // strictly before every DrawItem, every frame -- a correctness
  // requirement (an opaque DrawItem drawn first could leave a real depth
  // value the sky's own fixed depth would incorrectly pass against, sky
  // Pipeline's own depthWriteEnabled = false notwithstanding), not an
  // implementation convenience. nullptr draws no sky at all -- every
  // existing caller/scene without an environment is unaffected.
  //
  // Plan 0027 Milestone 9 (ADR-0072 D-1/P6): five new, all-borrowed,
  // required parameters appended after skyPipeline -- shadow
  // infrastructure is unconditionally created (Milestone 8), unlike
  // skyPipeline's own nullable shape, so none of these five are
  // pointers or carry a null case. shadowCasterDrawItems is
  // independent from drawItems above -- Renderer never derives one from
  // the other and never inspects Mesh layout; Runtime passes
  // shadowCasterDrawItems = drawItems when a directional light is
  // configured, an empty span otherwise. A new RenderGraph "shadow"
  // pass, compiled first, writes shadowMap; "draw" also reads it. The
  // shadow-map binding index (2 or 4) is decided by each PbrDirectLit
  // DrawItem's own Material::environmentBinding(), never a new
  // MaterialKind.
  //
  // Discovered during Implementation: appending five required
  // (non-default) parameters after environmentLighting/skyPipeline
  // above is not expressible while those two keep their own `= nullptr`
  // default (C++ forbids a non-default parameter after a defaulted
  // one). Both defaults are therefore dropped here -- environmentLighting/
  // skyPipeline remain the exact same nullable pointer types with the
  // exact same nullptr-means-"none" meaning, now simply always passed
  // explicitly. Every call site in the repository is updated in this
  // same commit (P9(e)); this is a mechanical, disclosed, zero-behavior
  // signature correction, not a design change.
  //
  // Plan 0031 (Spec 0031 Requirement 7/8, ADR-0075 Decision 6):
  // outputTransformExposureCompensationEv is the raw EV -- drawFrame()
  // itself computes and pushes the multiplier exactly once per call.
  // Precondition, enforced by ATLANTIS_CHECK_MSG (not merely
  // documented): finite and within
  // [kExposureCompensationEvMin, kExposureCompensationEvMax]
  // (src/renderer/src/exposure.h). This is the only real gate for
  // direct/non-asset callers (examples, fixtures, tests) -- Runtime's
  // own caller goes through cook/decode's own independent check first.
  //
  // Plan 0042 Milestone 3 (Spec 0042 R7/R8, ADR-0090 Decision 2): the draw
  // pass issues the sky, then every non-Blend item in drawItems' order,
  // then every Blend item back-to-front -- the order computeDrawOrder()
  // (draw_order.h) returns, each item sorted by objectToWorld applied to
  // its Mesh's localBoundsCentre(). cameraWorldPosition is optional and
  // trailing, so opaque-only callers are unchanged; it is required
  // (ATLANTIS_CHECK_MSG) once any draw item's Material is Blend. The shadow
  // pass skips Blend items in shadowCasterDrawItems: a blended surface
  // casts no shadow (Mask items still do, solidly).
  //
  // Plan 0044 (Spec 0044, ADR-0092): bloom is optional and trailing too.
  // A null bloom, or bloom->strength == 0, declares no bloom pass -- the
  // frame is exactly what it was without the parameter. Milestone 1 of
  // Plan 0044 records no bloom pass yet: a non-null bloom with
  // strength > 0 fails an ATLANTIS_CHECK_MSG until Milestone 2.
  //
  // Plan 0066 P3 (ADR-0133 D3): returns where it left colorTarget (its
  // finalColorState) and depthTarget; a caller that continues neither may
  // ignore the result. The parameters and passes are unchanged.
  // Spec 0196 / ADR 0237 D2: primary typed entry point; uniform across platforms.
  FrameEndStates drawFrame(atlantis::rhi::CommandList& commandList, const FrameRenderParams& params);

  // Legacy positional forwarding overload retained for existing tests/fixtures/examples.
  FrameEndStates drawFrame(atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& colorTarget,
                 atlantis::rhi::Texture& depthTarget, atlantis::rhi::Buffer& cameraUniformBuffer,
                 std::span<const DrawItem> drawItems, atlantis::rhi::ResourceState finalColorState,
                 atlantis::rhi::HdrColorTarget& hdrColorTarget,
                 atlantis::rhi::Buffer& fullscreenTriangleVertexBuffer,
                 atlantis::rhi::Buffer& fullscreenTriangleIndexBuffer,
                 atlantis::rhi::Pipeline& outputTransformPipeline, atlantis::rhi::Sampler& outputTransformSampler,
                 float outputTransformExposureCompensationEv, const EnvironmentLighting* environmentLighting,
                 atlantis::rhi::Pipeline* skyPipeline,
                 atlantis::rhi::ShadowMap& shadowMap, atlantis::rhi::Sampler& shadowMapSampler,
                 atlantis::rhi::Pipeline& shadowCastPipeline, atlantis::rhi::Buffer& shadowLightSpaceBuffer,
                 std::span<const DrawItem> shadowCasterDrawItems,
                 const std::optional<std::array<float, 3>>& cameraWorldPosition = std::nullopt,
                 const BloomInput* bloom = nullptr, const LocalShadowInput* localShadow = nullptr,
                 const PlanarReflectionInput* planar = nullptr, const ShadowGradeOutput* shadowGrade = nullptr,
                 const AmbientOcclusionInput* ambientOcclusion = nullptr,
                 const TemporalAntialiasingInput* temporal = nullptr,
                 const ScreenSpaceDiffuseGiInput* diffuseGi = nullptr, const LookLutOutput* lookLut = nullptr,
                 const DepthOfFieldInput* depthOfField = nullptr,
                 const DeferredFrameInput* deferred = nullptr,
                 bool blackSkyBackground = false);

  // Records a capture-only color and depth pass, leaving color ready for readback.
  // The caller owns and settles the command list and its bindings (ADR-0194).
  [[nodiscard]] bool drawBaseColorDiagnostic(rhi::CommandList& commandList, rhi::RenderTarget& target,
      rhi::Texture& depth, rhi::Buffer& uniforms, rhi::Pipeline& pipeline, const DrawItem& item);
  [[nodiscard]] bool drawMaterialDiagnostic(rhi::CommandList& commandList, rhi::RenderTarget& target,
      rhi::Texture& depth, rhi::Buffer& uniforms, rhi::Pipeline& pipeline, const DrawItem& item,
      const rhi::SampledTexture* texture);

  // Plan 0056 P5 (ADR-0108 D3; defined in ui_overlay.cpp): records one
  // RenderGraph pass, "ui_overlay", that clears `target` and draws `list`'s
  // commands into it in order -- each scissored to its clip and sampling the
  // font atlas or the Viewport (resources) -- then leaves `target` in
  // `finalState`. Writes the list into resources' vertex and index buffers;
  // retains nothing. Like drawFrame(), never submits or presents.
  void drawOverlay(atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target,
                   atlantis::rhi::ResourceState finalState, const UiDrawList& list,
                   const UiOverlayResources& resources);

  // Spec 0213 R1 / ADR 0254: alpha-blends 2D HUD quads/text over an already-rendered target (AttachmentLoad::Load).
  void drawHudOverlay(atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target,
                      atlantis::rhi::ResourceState incomingState, atlantis::rhi::ResourceState finalState,
                      const UiDrawList& list, const HudOverlayResources& resources);

  // Spec 0238 R4 / ADR 0279: renders 8-slot batched 2D UI groups via AttachmentLoad::Load RenderGraph pass(es).
  void drawUiBatches(atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target,
                     atlantis::rhi::ResourceState incomingState, atlantis::rhi::ResourceState finalState,
                     const UiBatchDrawList& list, const UiBatchPassResources& resources);

  // Plan 0066 P3 (ADR-0132 D3, ADR-0133 D5; defined in viewport_overlay.cpp):
  // records the Viewport overlay's RenderGraph passes after drawFrame()'s --
  // the selection outline, then the depth-tested primitives against `depth`
  // (read only), then the on-top ones -- into `target`, loading it and the
  // depth from `incoming` (the end states drawFrame() reported, never literal
  // ones), and leaves `target` in `finalColorState`. An empty list records
  // nothing and returns `incoming`, so a caller that will draw none must not
  // have asked drawFrame() to stop short of its final state. Writes the
  // list and the camera into resources' buffers; retains nothing; never
  // submits or presents. Returns the end states it left target and depth in.
  FrameEndStates drawViewportOverlay(atlantis::rhi::CommandList& commandList, atlantis::rhi::RenderTarget& target,
                                     atlantis::rhi::Texture& depth, FrameEndStates incoming,
                                     atlantis::rhi::ResourceState finalColorState, const ViewportOverlayCamera& camera,
                                     const ViewportOverlayDrawList& list, const ViewportOverlayResources& resources);
};

}  // namespace atlantis::renderer
