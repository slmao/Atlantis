#pragma once

#include <array>
#include <memory>
#include <optional>

#include <atlantis/result.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/sampled_texture.h>
#include <atlantis/rhi/sampler.h>
#include <atlantis/rhi/types.h>

namespace atlantis::renderer {

// Plan 0023 Milestone 5 (Spec 0023 D9's own Accepted Correction,
// 2026-08-30): the Renderer-owned, closed discriminator for which
// push-constant payload shape a Material's own Pipeline expects.
// Consumed by Renderer::drawFrame()'s own exhaustive switch (never a
// new DrawItem field) to decide which payload to build and push.
// PbrClearcoat added by Plan 0035 Milestone 2/ADR-0081 -- its own new,
// independent payload shape (PbrClearcoatPushConstants,
// src/renderer/src/pbr_clearcoat_push_constants.h), not a widening of
// PbrDirectLit's own 96-byte layout. PbrSheen added by Plan 0035
// Milestone 3/ADR-0081 -- same shape again (PbrSheenPushConstants,
// src/renderer/src/pbr_sheen_push_constants.h). PbrAnisotropic added by
// Plan 0035 Milestone 4/ADR-0081 -- same shape again
// (PbrAnisotropicPushConstants, src/renderer/src/pbr_anisotropic_push_constants.h).
enum class MaterialPushConstantLayout {
  ObjectToWorldOnly,
  PbrDirectLit,
  PbrClearcoat,
  PbrSheen,
  PbrAnisotropic,
  PbrTerrainSplat,
  PbrTerrainSplatArray,
};

// Spec 0313 / ADR 0347: borrowed 2x2 packed-atlas terrain splatting inputs owned by caller.
struct TerrainSplatBinding {
  const atlantis::rhi::SampledTexture* macroTintMap = nullptr;
  const atlantis::rhi::SampledTexture* layerAlbedoHeightAtlas = nullptr;
  const atlantis::rhi::SampledTexture* layerNormalAtlas = nullptr;
  const atlantis::rhi::SampledTexture* layerArmAtlas = nullptr;
  std::array<float, 4> layerTiling{0.2f, 0.2f, 0.2f, 0.2f};
  float heightContrast = 0.2f;
  float macroStrength = 1.0f;
  float normalStrength = 1.0f;
  bool meshUvTiling = false;
};

// Spec 0336 / ADR 0370: borrowed 8-layer Texture2DArray terrain splatting inputs owned by caller.
struct TerrainSplatArrayBinding {
  const atlantis::rhi::SampledTexture* splatWeightMap1 = nullptr;
  const atlantis::rhi::SampledTexture* macroTintMap = nullptr;
  const atlantis::rhi::SampledTexture* layerAlbedoHeightArray = nullptr;
  const atlantis::rhi::SampledTexture* layerNormalArray = nullptr;
  const atlantis::rhi::SampledTexture* layerArmArray = nullptr;
  std::array<float, 8> layerTiling{0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f, 0.2f};
  std::uint32_t layerCount = 4;
  float heightContrast = 0.2f;
  float macroStrength = 1.0f;
  float normalStrength = 1.0f;
  float antiTileStrength = 0.0f;
  float slopeTriplanarStrength = 0.0f;
  float slopeTriplanarThreshold = 0.72f;
  std::uint32_t slopeLayerIndex = 0;
  bool meshUvTiling = false;
};

enum class MaterialEnvironmentBinding { None, Ibl };

// Plan 0042 Milestone 1 (ADR-0090 Decision 4), extended by Spec 0261 / ADR 0298 D1:
// the Renderer's own copy of a material's alpha mode -- Renderer never names an
// Asset System type; the Runtime translates at realization. drawFrame() orders
// and filters by it (Blend draws back-to-front, Additive draws last state-sorted,
// and neither casts shadows or writes depth). The Pipeline's blend/depth-write
// state is chosen by the caller to match; this value does not configure the
// Pipeline itself.
enum class MaterialAlphaMode { Opaque, Mask, Blend, Additive };

[[nodiscard]] constexpr bool isTransparentAlphaMode(MaterialAlphaMode mode) noexcept {
  return mode == MaterialAlphaMode::Blend || mode == MaterialAlphaMode::Additive;
}

// Owns exactly one Pipeline (ADR-0022). Move-only, single-owner.
// Constructed once; the caller's own resize/format-change contract
// (Plan 0007 Section 13) is responsible for destroying and recreating a
// Material's Pipeline when the bound color/depth format changes -- never
// Renderer's job. Not internally thread-safe; caller-thread-only
// (ADR-0004).
//
// sampledTexture/sampler (Spec 0016/D3): borrowed, non-owning, optional --
// nullable raw pointers, not references, because the binding is genuinely
// optional (an untextured Material, like every one that predates this
// Spec, passes neither). Both-or-neither is checked exactly once, in the
// constructor -- there is no setter for either pointer, so there is no
// other entry point where the invariant could be violated, and no rebind
// path of any kind: once constructed, a Material's own texture/sampler
// binding is fixed for its entire lifetime, matching pipeline_'s own
// already-established no-setter shape. Ownership/destruction-order
// contract: the caller-owning composition root -- never Material itself
// -- must keep any SampledTexture/Sampler it passes here alive for at
// least as long as this Material is used in any drawFrame() call, and
// must destroy this Material before destroying either of them.
// Plan 0023 Milestone 5: pushConstantLayout/baseColorFactor/
// metallicFactor/roughnessFactor are set exactly once, in the
// constructor's own initializer list, and never reassigned anywhere
// else -- "immutable" by encapsulation (no setter), never by a
// const-qualified member, which would silently delete this class's own
// existing `= default` move-constructor/move-assignment operator (the
// real defect Spec 0023 D9's own Accepted Correction closed).
// MaterialEnvironmentBinding (Spec 0025/P3) is likewise immutable by
// encapsulation. None is the compatibility default; Ibl requires the
// caller to supply EnvironmentLighting to every drawFrame() use.
class Material {
 public:
  // Plan 0029 Section P14 (ADR-0074 Section 2): normalMapTexture is a
  // new, optional, trailing, borrowed, non-owning pointer -- not a
  // second texture+sampler pair. It reuses this Material's own existing
  // sampler (Section 1 item 5, ADR-0074) -- introducing a second
  // Sampler* member would imply a second, real sampler slot nothing
  // ever populates differently. Two invariants, checked once here
  // alongside the existing both-or-neither check: a normal map may
  // never be constructed without the base-color pair also present
  // (both are sampled through the one, same sampler_), and a normal
  // map may only be constructed on a Material whose push-constant
  // layout is PbrDirectLit -- the only layout the two normal-map
  // shaders use. Ownership/destruction-order contract identical in
  // kind to sampledTexture/sampler above.
  // Plan 0035 Milestone 2/ADR-0081: clearcoatFactor/clearcoatRoughness
  // are the final, new trailing parameters -- every pre-existing call
  // site continues to compile and behave unchanged, defaulting to 0.0f
  // (the same "inert, no clearcoat" default MaterialAssetData's own
  // field already establishes).
  explicit Material(std::unique_ptr<atlantis::rhi::Pipeline> pipeline, MaterialPushConstantLayout pushConstantLayout,
                     const atlantis::rhi::SampledTexture* sampledTexture = nullptr,
                     const atlantis::rhi::Sampler* sampler = nullptr,
                     std::array<float, 4> baseColorFactor = {1.0f, 1.0f, 1.0f, 1.0f}, float metallicFactor = 1.0f,
                     float roughnessFactor = 1.0f,
                     MaterialEnvironmentBinding environmentBinding = MaterialEnvironmentBinding::None,
                     const atlantis::rhi::SampledTexture* normalMapTexture = nullptr, float clearcoatFactor = 0.0f,
                     float clearcoatRoughness = 0.0f, std::array<float, 3> sheenColor = {0.0f, 0.0f, 0.0f},
                     float sheenRoughness = 0.0f, float anisotropyFactor = 0.0f,
                     float anisotropyRotation = 0.0f,
                     std::array<float, 3> emissiveFactor = {0.0f, 0.0f, 0.0f},
                     MaterialAlphaMode alphaMode = MaterialAlphaMode::Opaque, float alphaCutoff = 0.0f,
                     const atlantis::rhi::SampledTexture* emissiveTexture = nullptr,
                     const atlantis::rhi::SampledTexture* metallicRoughnessMap = nullptr,
                     const atlantis::rhi::SampledTexture* occlusionMap = nullptr,
                     bool mirrorBackfaceNormal = false,
                     std::optional<TerrainSplatBinding> terrainSplat = std::nullopt,
                     std::optional<TerrainSplatArrayBinding> terrainSplatArray = std::nullopt) noexcept;
  ~Material() = default;

  Material(const Material&) = delete;
  Material& operator=(const Material&) = delete;
  Material(Material&&) noexcept = default;
  Material& operator=(Material&&) noexcept = default;

  [[nodiscard]] atlantis::rhi::Pipeline& pipeline() const noexcept { return *pipeline_; }
  // The caller replaces this owner only at a settled frame boundary. The
  // material cannot be recorded while the caller is rebuilding its pipeline.
  void replacePipeline(std::unique_ptr<rhi::Pipeline> pipeline, bool deferred) {
    pipeline_ = std::move(pipeline);
    deferredPipeline_ = deferred;
  }
  [[nodiscard]] bool deferredPipeline() const noexcept { return deferredPipeline_; }
  [[nodiscard]] bool isLitTextured() const noexcept { return litTextured_; }
  void setLitTextured() noexcept { litTextured_ = true; }
  [[nodiscard]] const atlantis::rhi::SampledTexture* sampledTexture() const noexcept { return sampledTexture_; }
  [[nodiscard]] const atlantis::rhi::Sampler* sampler() const noexcept { return sampler_; }
  [[nodiscard]] MaterialPushConstantLayout pushConstantLayout() const noexcept { return pushConstantLayout_; }
  [[nodiscard]] const std::array<float, 4>& baseColorFactor() const noexcept { return baseColorFactor_; }
  [[nodiscard]] float metallicFactor() const noexcept { return metallicFactor_; }
  [[nodiscard]] float roughnessFactor() const noexcept { return roughnessFactor_; }
  [[nodiscard]] MaterialEnvironmentBinding environmentBinding() const noexcept { return environmentBinding_; }
  // No normalMapSampler() accessor -- sampler() above already covers
  // it (Section 1 item 5, ADR-0074).
  [[nodiscard]] const atlantis::rhi::SampledTexture* normalMapTexture() const noexcept { return normalMapTexture_; }
  // Plan 0035 Milestone 2/ADR-0081: identical in kind to
  // metallicFactor()/roughnessFactor() above -- immutable by
  // encapsulation, meaningful only when pushConstantLayout() ==
  // PbrClearcoat.
  [[nodiscard]] float clearcoatFactor() const noexcept { return clearcoatFactor_; }
  [[nodiscard]] float clearcoatRoughness() const noexcept { return clearcoatRoughness_; }
  // Plan 0035 Milestone 3/ADR-0081: identical in kind to
  // clearcoatFactor()/clearcoatRoughness() above -- immutable by
  // encapsulation, meaningful only when pushConstantLayout() ==
  // PbrSheen.
  [[nodiscard]] const std::array<float, 3>& sheenColor() const noexcept { return sheenColor_; }
  [[nodiscard]] float sheenRoughness() const noexcept { return sheenRoughness_; }
  // Plan 0035 Milestone 4/ADR-0081: identical in kind to
  // sheenColor()/sheenRoughness() above -- immutable by encapsulation,
  // meaningful only when pushConstantLayout() == PbrAnisotropic.
  [[nodiscard]] float anisotropyFactor() const noexcept { return anisotropyFactor_; }
  [[nodiscard]] float anisotropyRotation() const noexcept { return anisotropyRotation_; }
  // Plan 0041 Milestone 2 (Spec 0041 R7): meaningful for all four PBR
  // layouts; always (0, 0, 0) for ObjectToWorldOnly, whose shaders have
  // no emissive term.
  [[nodiscard]] const std::array<float, 3>& emissiveFactor() const noexcept { return emissiveFactor_; }
  // Plan 0042 Milestone 1: Mask/Blend only on the four PBR layouts
  // (checked at construction); always Opaque for ObjectToWorldOnly.
  // Mask + standard PBR normal map only. Raster backfaces negate the normal
  // component after constructing the unchanged tangent and bitangent.
  [[nodiscard]] bool mirrorBackfaceNormal() const noexcept { return mirrorBackfaceNormal_; }
  [[nodiscard]] MaterialAlphaMode alphaMode() const noexcept { return alphaMode_; }
  // Plan 0042 Milestone 2 (Spec 0042 R6): the PBR shaders discard a
  // fragment whose alpha is below this. In [0, 1], and exactly 0 unless
  // alphaMode() == Mask (checked at construction) -- alpha >= 0 always, so
  // a 0 cutoff never discards and Opaque/Blend output is unchanged.
  [[nodiscard]] float alphaCutoff() const noexcept { return alphaCutoff_; }
  // Plan 0046 Milestone 1 (ADR-0096, Plan 0046 P2): borrowed, sampled
  // through sampler() like the normal map. Material realization passes a
  // non-null one for every PBR material (the material's own, or the
  // caller's 1x1 white default); null only on the non-PBR layouts
  // (checked at construction) and on renderer-only test doubles.
  [[nodiscard]] const atlantis::rhi::SampledTexture* emissiveTexture() const noexcept { return emissiveTexture_; }
  [[nodiscard]] const atlantis::rhi::SampledTexture* occlusionMap() const noexcept { return occlusionMap_; }
  [[nodiscard]] const atlantis::rhi::SampledTexture* metallicRoughnessMap() const noexcept {
    return metallicRoughnessMap_;
  }
  [[nodiscard]] const TerrainSplatBinding* terrainSplat() const noexcept {
    return terrainSplat_.has_value() ? &*terrainSplat_ : nullptr;
  }
  [[nodiscard]] const TerrainSplatArrayBinding* terrainSplatArray() const noexcept {
    return terrainSplatArray_.has_value() ? &*terrainSplatArray_ : nullptr;
  }

 private:
  bool deferredPipeline_ = false;
  bool litTextured_ = false;
  std::unique_ptr<atlantis::rhi::Pipeline> pipeline_;
  const atlantis::rhi::SampledTexture* sampledTexture_ = nullptr;  // borrowed, never owned
  const atlantis::rhi::Sampler* sampler_ = nullptr;                // borrowed, never owned
  MaterialPushConstantLayout pushConstantLayout_;
  std::array<float, 4> baseColorFactor_{1.0f, 1.0f, 1.0f, 1.0f};
  float metallicFactor_ = 1.0f;
  float roughnessFactor_ = 1.0f;
  MaterialEnvironmentBinding environmentBinding_ = MaterialEnvironmentBinding::None;
  const atlantis::rhi::SampledTexture* normalMapTexture_ = nullptr;  // borrowed, never owned
  float clearcoatFactor_ = 0.0f;
  float clearcoatRoughness_ = 0.0f;
  std::array<float, 3> sheenColor_{0.0f, 0.0f, 0.0f};
  float sheenRoughness_ = 0.0f;
  float anisotropyFactor_ = 0.0f;
  float anisotropyRotation_ = 0.0f;
  std::array<float, 3> emissiveFactor_{0.0f, 0.0f, 0.0f};
  MaterialAlphaMode alphaMode_ = MaterialAlphaMode::Opaque;
  float alphaCutoff_ = 0.0f;
  const atlantis::rhi::SampledTexture* emissiveTexture_ = nullptr;  // borrowed, never owned
  const atlantis::rhi::SampledTexture* metallicRoughnessMap_ = nullptr;
  const atlantis::rhi::SampledTexture* occlusionMap_ = nullptr;
  bool mirrorBackfaceNormal_ = false;
  std::optional<TerrainSplatBinding> terrainSplat_;
  std::optional<TerrainSplatArrayBinding> terrainSplatArray_;
};

enum class CreateMaterialError {
  PipelineCreationFailed,
};

// Convenience free function -- NOT a Renderer method (ADR-0022: Renderer
// never creates a Material). Each call produces a new, independent
// Material -- no cache, no deduplication. sampledTexture/sampler
// (Spec 0016/D3) default to nullptr -- every pre-existing call site
// compiles and behaves unchanged; a caller building a textured Material
// passes both (Material's own constructor enforces both-or-neither).
// Plan 0023 Milestone 5: pushConstantLayout/baseColorFactor/
// metallicFactor/roughnessFactor are new, appended trailing parameters
// (never inserted earlier in the list) -- every pre-existing call site
// across tests/examples/fixtures continues to compile and behave
// unchanged, defaulting to MaterialPushConstantLayout::ObjectToWorldOnly
// exactly as today. material_realization.cpp's own kind-dispatched call
// sites pass pushConstantLayout explicitly, never relying on this
// default, per Spec 0023 D9's own Accepted Correction.
// environmentBinding is the final trailing compatibility parameter and
// defaults to None.
// Plan 0029 Section P14: normalMapTexture was the final, new trailing
// parameter at that time -- every pre-existing call site continued to
// compile and behave unchanged, defaulting to nullptr. Plan 0035
// Milestone 2/ADR-0081: clearcoatFactor/clearcoatRoughness are now the
// final trailing parameters, same compatibility shape, defaulting to
// 0.0f. Plan 0041 Milestone 2: emissiveFactor is now the final trailing
// parameter, same compatibility shape, defaulting to (0, 0, 0). Plan 0046
// Milestone 1: emissiveTexture is now the final trailing parameter,
// defaulting to nullptr.
[[nodiscard]] atlantis::Result<Material, CreateMaterialError> createMaterial(
    atlantis::rhi::Device& device, const atlantis::rhi::PipelineCreateParams& params,
    const atlantis::rhi::SampledTexture* sampledTexture = nullptr, const atlantis::rhi::Sampler* sampler = nullptr,
    MaterialPushConstantLayout pushConstantLayout = MaterialPushConstantLayout::ObjectToWorldOnly,
    std::array<float, 4> baseColorFactor = {1.0f, 1.0f, 1.0f, 1.0f}, float metallicFactor = 1.0f,
    float roughnessFactor = 1.0f, MaterialEnvironmentBinding environmentBinding = MaterialEnvironmentBinding::None,
    const atlantis::rhi::SampledTexture* normalMapTexture = nullptr, float clearcoatFactor = 0.0f,
    float clearcoatRoughness = 0.0f, std::array<float, 3> sheenColor = {0.0f, 0.0f, 0.0f},
    float sheenRoughness = 0.0f, float anisotropyFactor = 0.0f, float anisotropyRotation = 0.0f,
    std::array<float, 3> emissiveFactor = {0.0f, 0.0f, 0.0f},
    MaterialAlphaMode alphaMode = MaterialAlphaMode::Opaque, float alphaCutoff = 0.0f,
    const atlantis::rhi::SampledTexture* emissiveTexture = nullptr,
    const atlantis::rhi::SampledTexture* metallicRoughnessMap = nullptr,
    const atlantis::rhi::SampledTexture* occlusionMap = nullptr,
    bool mirrorBackfaceNormal = false,
    std::optional<TerrainSplatBinding> terrainSplat = std::nullopt,
    std::optional<TerrainSplatArrayBinding> terrainSplatArray = std::nullopt);

}  // namespace atlantis::renderer
