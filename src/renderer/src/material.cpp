#include <atlantis/renderer/material.h>

#include <atlantis/assert.h>

namespace atlantis::renderer {

Material::Material(std::unique_ptr<atlantis::rhi::Pipeline> pipeline, MaterialPushConstantLayout pushConstantLayout,
                    const atlantis::rhi::SampledTexture* sampledTexture, const atlantis::rhi::Sampler* sampler,
                    std::array<float, 4> baseColorFactor, float metallicFactor, float roughnessFactor,
                    MaterialEnvironmentBinding environmentBinding,
                    const atlantis::rhi::SampledTexture* normalMapTexture, float clearcoatFactor,
                    float clearcoatRoughness, std::array<float, 3> sheenColor, float sheenRoughness,
                    float anisotropyFactor, float anisotropyRotation, std::array<float, 3> emissiveFactor,
                    MaterialAlphaMode alphaMode, float alphaCutoff,
                    const atlantis::rhi::SampledTexture* emissiveTexture,
                    const atlantis::rhi::SampledTexture* metallicRoughnessMap,
                    const atlantis::rhi::SampledTexture* occlusionMap, bool mirrorBackfaceNormal,
                    std::optional<TerrainSplatBinding> terrainSplat,
                    std::optional<TerrainSplatArrayBinding> terrainSplatArray) noexcept
    : pipeline_(std::move(pipeline)),
      sampledTexture_(sampledTexture),
      sampler_(sampler),
      pushConstantLayout_(pushConstantLayout),
      baseColorFactor_(baseColorFactor),
      metallicFactor_(metallicFactor),
      roughnessFactor_(roughnessFactor),
      environmentBinding_(environmentBinding),
      normalMapTexture_(normalMapTexture),
      clearcoatFactor_(clearcoatFactor),
      clearcoatRoughness_(clearcoatRoughness),
      sheenColor_(sheenColor),
      sheenRoughness_(sheenRoughness),
      anisotropyFactor_(anisotropyFactor),
      anisotropyRotation_(anisotropyRotation),
      emissiveFactor_(emissiveFactor),
      alphaMode_(alphaMode),
      alphaCutoff_(alphaCutoff),
      emissiveTexture_(emissiveTexture), metallicRoughnessMap_(metallicRoughnessMap), occlusionMap_(occlusionMap),
      mirrorBackfaceNormal_(mirrorBackfaceNormal),
      terrainSplat_(std::move(terrainSplat)),
      terrainSplatArray_(std::move(terrainSplatArray)) {
  const bool isTerrainSplat = pushConstantLayout_ == MaterialPushConstantLayout::PbrTerrainSplat;
  const bool isTerrainSplatArray = pushConstantLayout_ == MaterialPushConstantLayout::PbrTerrainSplatArray;
  ATLANTIS_CHECK(isTerrainSplat == terrainSplat_.has_value());
  ATLANTIS_CHECK(isTerrainSplatArray == terrainSplatArray_.has_value());
  ATLANTIS_CHECK(!isTerrainSplat ||
                 (sampledTexture_ != nullptr && sampler_ != nullptr &&
                  alphaMode_ == MaterialAlphaMode::Opaque && normalMapTexture_ == nullptr &&
                  emissiveTexture_ == nullptr && metallicRoughnessMap_ == nullptr && occlusionMap_ == nullptr &&
                  !mirrorBackfaceNormal_ && terrainSplat_->macroTintMap != nullptr &&
                  terrainSplat_->layerAlbedoHeightAtlas != nullptr && terrainSplat_->layerNormalAtlas != nullptr &&
                  terrainSplat_->layerArmAtlas != nullptr));
  ATLANTIS_CHECK(!isTerrainSplatArray ||
                 (sampledTexture_ != nullptr && sampler_ != nullptr &&
                  alphaMode_ == MaterialAlphaMode::Opaque && normalMapTexture_ == nullptr &&
                  emissiveTexture_ == nullptr && metallicRoughnessMap_ == nullptr && occlusionMap_ == nullptr &&
                  !mirrorBackfaceNormal_ && terrainSplatArray_->splatWeightMap1 != nullptr &&
                  terrainSplatArray_->macroTintMap != nullptr &&
                  terrainSplatArray_->layerAlbedoHeightArray != nullptr &&
                  terrainSplatArray_->layerNormalArray != nullptr && terrainSplatArray_->layerArmArray != nullptr &&
                  terrainSplatArray_->layerCount >= 1u && terrainSplatArray_->layerCount <= 8u));
  ATLANTIS_CHECK(!mirrorBackfaceNormal_ ||
                 (pushConstantLayout_ == MaterialPushConstantLayout::PbrDirectLit &&
                  alphaMode_ == MaterialAlphaMode::Mask && normalMapTexture_ && clearcoatFactor_ == 0 &&
                  clearcoatRoughness_ == 0 && sheenColor_ == std::array<float, 3>{} && sheenRoughness_ == 0 &&
                  anisotropyFactor_ == 0 && anisotropyRotation_ == 0));
  ATLANTIS_CHECK(!occlusionMap || (environmentBinding_ == MaterialEnvironmentBinding::Ibl &&
                 pushConstantLayout_ == MaterialPushConstantLayout::PbrDirectLit &&
                 (alphaMode_ == MaterialAlphaMode::Opaque || alphaMode_ == MaterialAlphaMode::Mask) &&
                 sampledTexture_));
  ATLANTIS_CHECK(metallicRoughnessMap == nullptr ||
                 (pushConstantLayout_ == MaterialPushConstantLayout::PbrDirectLit &&
                  (environmentBinding_ == MaterialEnvironmentBinding::None || occlusionMap) &&
                  (alphaMode_ == MaterialAlphaMode::Opaque || alphaMode_ == MaterialAlphaMode::Mask) &&
                  sampledTexture_ != nullptr));
  ATLANTIS_CHECK((sampledTexture_ == nullptr) == (sampler_ == nullptr));
  // Plan 0029 Section P14 (ADR-0074 Section 2): a normal map may never
  // be constructed without the base-color pair also present -- both
  // are sampled through the one, same sampler_.
  ATLANTIS_CHECK(normalMapTexture_ == nullptr || sampledTexture_ != nullptr);
  // A normal map may only be constructed on a Material whose push-
  // constant layout is PbrDirectLit, PbrClearcoat, PbrSheen, or
  // PbrAnisotropic (Plan 0035 Milestones 2/3/4 ADR-0081 widening) --
  // the only layouts whose own shaders declare a normal-map binding.
  ATLANTIS_CHECK(normalMapTexture_ == nullptr || pushConstantLayout_ == MaterialPushConstantLayout::PbrDirectLit ||
                 pushConstantLayout_ == MaterialPushConstantLayout::PbrClearcoat ||
                 pushConstantLayout_ == MaterialPushConstantLayout::PbrSheen ||
                 pushConstantLayout_ == MaterialPushConstantLayout::PbrAnisotropic);
  // Plan 0042 Milestone 1 (Spec 0042 R2): only the PBR shaders can honour
  // a non-Opaque mode.
  ATLANTIS_CHECK(alphaMode_ == MaterialAlphaMode::Opaque ||
                 pushConstantLayout_ != MaterialPushConstantLayout::ObjectToWorldOnly);
  // Plan 0042 Milestone 2 (Spec 0042 R6): the golden-neutral invariant --
  // only a Mask material may push a non-zero cutoff.
  ATLANTIS_CHECK(alphaCutoff_ >= 0.0f && alphaCutoff_ <= 1.0f);
  ATLANTIS_CHECK(alphaMode_ == MaterialAlphaMode::Mask || alphaCutoff_ == 0.0f);
  // Plan 0046 Milestone 1 (ADR-0096): the normal map's two invariants --
  // sampled through sampler_, and only the PBR shaders declare the slot.
  ATLANTIS_CHECK(emissiveTexture_ == nullptr || sampledTexture_ != nullptr);
  ATLANTIS_CHECK(emissiveTexture_ == nullptr || pushConstantLayout_ != MaterialPushConstantLayout::ObjectToWorldOnly);
}

atlantis::Result<Material, CreateMaterialError> createMaterial(
    atlantis::rhi::Device& device, const atlantis::rhi::PipelineCreateParams& params,
    const atlantis::rhi::SampledTexture* sampledTexture, const atlantis::rhi::Sampler* sampler,
    MaterialPushConstantLayout pushConstantLayout, std::array<float, 4> baseColorFactor, float metallicFactor,
    float roughnessFactor, MaterialEnvironmentBinding environmentBinding,
    const atlantis::rhi::SampledTexture* normalMapTexture, float clearcoatFactor, float clearcoatRoughness,
    std::array<float, 3> sheenColor, float sheenRoughness, float anisotropyFactor, float anisotropyRotation,
    std::array<float, 3> emissiveFactor, MaterialAlphaMode alphaMode, float alphaCutoff,
    const atlantis::rhi::SampledTexture* emissiveTexture,
    const atlantis::rhi::SampledTexture* metallicRoughnessMap,
    const atlantis::rhi::SampledTexture* occlusionMap, bool mirrorBackfaceNormal,
    std::optional<TerrainSplatBinding> terrainSplat,
    std::optional<TerrainSplatArrayBinding> terrainSplatArray) {
  using ResultT = atlantis::Result<Material, CreateMaterialError>;

  auto pipelineResult = device.createPipeline(params);
  if (pipelineResult.isErr()) {
    return ResultT::Err(CreateMaterialError::PipelineCreationFailed);
  }
  return ResultT::Ok(Material(std::move(pipelineResult.value()), pushConstantLayout, sampledTexture, sampler,
                               baseColorFactor, metallicFactor, roughnessFactor, environmentBinding, normalMapTexture,
                               clearcoatFactor, clearcoatRoughness, sheenColor, sheenRoughness, anisotropyFactor,
                               anisotropyRotation, emissiveFactor, alphaMode, alphaCutoff, emissiveTexture, metallicRoughnessMap,
                               occlusionMap, mirrorBackfaceNormal, std::move(terrainSplat),
                               std::move(terrainSplatArray)));
}

}  // namespace atlantis::renderer
