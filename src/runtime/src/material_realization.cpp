#include <atlantis/profile.h>
#include <atlantis/runtime/material_realization.h>

#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/assert.h>
#include <atlantis/log.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/render_graph/render_graph_builder.h>
#include <atlantis/renderer/material.h>

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <span>
#include <string>
#include <vector>

namespace atlantis::runtime {

namespace {

using atlantis::asset_system::MaterialSamplerAddressMode;
using atlantis::asset_system::MaterialSamplerFilter;
using atlantis::asset_system::TextureColorSpace;
using atlantis::asset_system::TextureDataLayout;
using atlantis::renderer::createMaterial;
using atlantis::rhi::AddressMode;
using atlantis::rhi::BufferPurpose;
using atlantis::rhi::DepthFormat;
using atlantis::rhi::Extent2D;
using atlantis::rhi::Filter;
using atlantis::rhi::SampledTextureCreateParams;
using atlantis::rhi::SampledTextureFormat;
using atlantis::rhi::SamplerCreateParams;

// Composition-root translation (this module, never Asset System --
// matching Spec 0016/D8's own module-boundary precedent, already
// established by every other Runtime/fixture composition root that
// touches TextureColorSpace).
// Spec 0038: the layout dimension joins the color-space dimension --
// still a pure, total function over the pair, still never an Asset
// System concern (the same composition-root translation point).
[[nodiscard]] SampledTextureFormat toSampledTextureFormat(TextureColorSpace colorSpace,
                                                           TextureDataLayout layout) {
  const bool srgb = colorSpace == TextureColorSpace::Srgb;
  switch (layout) {
    case TextureDataLayout::Rgba8:
      return srgb ? SampledTextureFormat::Rgba8Srgb : SampledTextureFormat::Rgba8Unorm;
    case TextureDataLayout::Bc7:
      return srgb ? SampledTextureFormat::Bc7Srgb : SampledTextureFormat::Bc7Unorm;
    case TextureDataLayout::Astc4x4:
      return srgb ? SampledTextureFormat::Astc4x4Srgb : SampledTextureFormat::Astc4x4Unorm;
    case TextureDataLayout::LookLutRgba16Float:
      return SampledTextureFormat::Rgba16Float;
  }
  return SampledTextureFormat::Rgba8Unorm;
}

[[nodiscard]] Filter toFilter(MaterialSamplerFilter filter) {
  switch (filter) {
    case MaterialSamplerFilter::Nearest:
      return Filter::Nearest;
    case MaterialSamplerFilter::Linear:
      return Filter::Linear;
  }
  return Filter::Linear;
}

[[nodiscard]] AddressMode toAddressMode(MaterialSamplerAddressMode addressMode) {
  switch (addressMode) {
    case MaterialSamplerAddressMode::Repeat:
      return AddressMode::Repeat;
    case MaterialSamplerAddressMode::ClampToEdge:
      return AddressMode::ClampToEdge;
  }
  return AddressMode::Repeat;
}

// Spec 0045 (ADR-0093 Decision 3): one upload region per mip level of
// data, at the offsets asset_system::textureMipLevels() -- the single
// layout authority -- gives for the chain in pixelBytes.
[[nodiscard]] std::vector<atlantis::rhi::SampledTextureUploadRegion> textureUploadRegions(
    const atlantis::asset_system::TextureAssetData& data) {
  const auto levels = atlantis::asset_system::textureMipLevels(data.width, data.height, data.layout, data.mipCount);
  const std::uint64_t perLayerBytes =
      atlantis::asset_system::textureMipChainByteCount(data.width, data.height, data.layout, data.mipCount);
  const std::uint32_t layers = data.isArray ? data.arrayLayers : 1U;
  std::vector<atlantis::rhi::SampledTextureUploadRegion> regions;
  regions.reserve(static_cast<std::size_t>(layers) * levels.size());
  for (std::uint32_t layer = 0; layer < layers; ++layer) {
    const std::uint64_t layerOffset = static_cast<std::uint64_t>(layer) * perLayerBytes;
    for (std::uint32_t mip = 0; mip < levels.size(); ++mip) {
      regions.push_back({.bufferOffsetBytes = static_cast<std::size_t>(layerOffset + levels[mip].offsetBytes),
                         .mipLevel = mip,
                         .arrayLayer = layer,
                         .extent = Extent2D{levels[mip].width, levels[mip].height}});
    }
  }
  return regions;
}

// Mirrors textured_quad_fixture.cpp's own buildTextureUploadPass()
// exactly -- duplicated, not shared, matching that file's own disclosed
// scope note (this module and tests/image_regression/ share no
// existing private-header dependency). Declares SampledTexture as the
// one tracked resource, with only a single TransferDestination usage on
// this pass; the trailing TransferDestination -> ShaderRead transition
// is reached via the caller's own ResourceBinding::finalState, not a
// second usage on this same pass.
// Spec 0045: every mip level in one copy -- regions borrows the
// candidate's own region vector, alive until the graph executes.
void buildTextureUploadPass(atlantis::render_graph::RenderGraphBuilder& builder, atlantis::rhi::Buffer& stagingBuffer,
                             atlantis::rhi::SampledTexture& destination,
                             std::span<const atlantis::rhi::SampledTextureUploadRegion> regions) {
  const auto resource = builder.declareResource("material-texture-upload");
  const auto pass = builder.declarePass("MaterialTextureUpload");
  builder.writes(pass, resource, atlantis::rhi::ResourceState::TransferDestination);
  builder.setExecute(pass, [&stagingBuffer, &destination, regions](atlantis::rhi::CommandList& cmd) {
    cmd.copyBufferToTexture(stagingBuffer, destination, regions);
  });
}

[[nodiscard]] std::optional<MaterialRealizationError> createBaseColorUpload(
    atlantis::rhi::Device& device, const atlantis::asset_system::TextureAssetData& data,
    RealizedMaterialCandidate& candidate) {
  auto texture = device.createSampledTexture(SampledTextureCreateParams{
      .extent = Extent2D{data.width, data.height},
      .format = toSampledTextureFormat(data.colorSpace, data.layout),
      .dimension = data.isArray ? atlantis::rhi::SampledTextureDimension::Texture2DArray
                                : atlantis::rhi::SampledTextureDimension::Texture2D,
      .mipLevelCount = data.mipCount,
      .arrayLayerCount = data.isArray ? data.arrayLayers : 1U,
      .debugName = ATL_DEBUG_NAME("texture:" + atlantis::asset_system::toHexString(candidate.textureAssetId))});
  if (texture.isErr()) return MaterialRealizationError::SampledTextureCreateFailed;
  candidate.newSampledTexture = std::move(texture.value());

  const auto stagingBytes = data.pixelBytes.size();
  auto staging = device.createBuffer(
      {.purpose = BufferPurpose::Staging,
       .sizeBytes = stagingBytes,
       .debugName = ATL_DEBUG_NAME("staging:texture:" + atlantis::asset_system::toHexString(candidate.textureAssetId))});
  if (staging.isErr()) return MaterialRealizationError::StagingBufferCreateFailed;
  std::memcpy(staging.value()->mappedData(), data.pixelBytes.data(), stagingBytes);
  candidate.stagingBuffer = std::move(staging.value());
  candidate.uploadRegions = textureUploadRegions(data);
  return std::nullopt;
}

[[nodiscard]] auto createMaterialSampler(atlantis::rhi::Device& device,
                                         const atlantis::asset_system::MaterialAssetData& data,
                                         [[maybe_unused]] const RealizedMaterialCandidate& candidate,
                                         std::uint32_t deepestMipLevel) {
  const Filter filter = toFilter(data.filter);
  const AddressMode addressMode =
      data.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplat      ? AddressMode::ClampToEdge
      : data.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplatArray ? AddressMode::Repeat
                                                                                : toAddressMode(data.addressMode);
  return device.createSampler(SamplerCreateParams{
      .filter = filter,
      .addressMode = addressMode,
      .mipFilter = deepestMipLevel > 0 && filter == Filter::Linear
                       ? atlantis::rhi::MipFilter::Linear
                       : atlantis::rhi::MipFilter::Nearest,
      .maxLod = static_cast<float>(deepestMipLevel),
      .debugName = ATL_DEBUG_NAME("sampler:" + atlantis::asset_system::toHexString(candidate.materialAssetId))});
}

struct ShaderPairRef {
  const atlantis::rhi::VertexInputLayout* vertexInputLayout;
  const std::vector<std::uint32_t>* vertexSpirv;
  const std::vector<std::uint32_t>* fragmentSpirv;
};

// Plan 0019 Section P6: the one, single Runtime-private dispatch point
// selecting a MaterialKind's own real, built-in shader pair --
// realizeOneMaterialCandidate() calls this, never its own separate
// switch. No `default:` label -- MaterialKind
// gaining a third enumerator without a matching case here is a build-time
// C4062 error, not a silent fallback (this target already carries
// /w14062, CMakeLists.txt). The ATLANTIS_CHECK_MSG(false, ...) after the
// switch is a genuinely unreachable, fail-fast guard (never a silent
// default value) -- reached only if a future MaterialKind enumerator is
// added AND its own C4062-flagged missing case is force-suppressed,
// which this codebase's own /WX build configuration does not permit to
// happen silently.
[[nodiscard]] ShaderPairRef selectShaderPair(
    atlantis::asset_system::MaterialKind kind, const atlantis::rhi::VertexInputLayout& unlitTexturedVertexInputLayout,
    const std::vector<std::uint32_t>& unlitTexturedVertexSpirv,
    const std::vector<std::uint32_t>& unlitTexturedFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& litTexturedVertexInputLayout,
    const std::vector<std::uint32_t>& litTexturedVertexSpirv,
    const std::vector<std::uint32_t>& litTexturedFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrDirectLitVertexInputLayout,
    const std::vector<std::uint32_t>& pbrDirectLitVertexSpirv,
    const std::vector<std::uint32_t>& pbrDirectLitFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrDirectLitNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrDirectLitNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrDirectLitNormalMapFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrIblNormalMapFragmentSpirv,
    // Plan 0035 Milestone 2 (ADR-0081): PbrClearcoat's own two IBL-lit
    // trios -- see this file's own realizeOneMaterialCandidate() header
    // comment for the full parameter-list rationale.
    const atlantis::rhi::VertexInputLayout& pbrClearcoatIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrClearcoatIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrClearcoatIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrClearcoatIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrClearcoatIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrClearcoatIblNormalMapFragmentSpirv,
    // Plan 0035 Milestone 3 (ADR-0081): PbrSheen's own two IBL-lit
    // trios, same insertion point/shape as the PbrClearcoat pair above.
    const atlantis::rhi::VertexInputLayout& pbrSheenIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrSheenIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrSheenIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrSheenIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrSheenIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrSheenIblNormalMapFragmentSpirv,
    // Plan 0035 Milestone 4 (ADR-0081): PbrAnisotropic's own two IBL-lit
    // trios, same insertion point/shape as the PbrClearcoat/PbrSheen
    // pairs above. Both variants (not just NormalMap) need the tangent
    // vertex attribute -- their vertexInputLayout is always
    // pbrNormalMapVertexLayout()-shaped, never pbrDirectLitVertexLayout()
    // -shaped, so both trios below are threaded from the caller's own
    // *NormalMapVertexInputLayout binding (see runtime_application.cpp).
    const atlantis::rhi::VertexInputLayout& pbrAnisotropicIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrAnisotropicIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrAnisotropicIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrAnisotropicIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrAnisotropicIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrAnisotropicIblNormalMapFragmentSpirv, bool environmentEnabled,
    bool hasNormalMap) {
  switch (kind) {
    case atlantis::asset_system::MaterialKind::UnlitTextured:
      return {&unlitTexturedVertexInputLayout, &unlitTexturedVertexSpirv, &unlitTexturedFragmentSpirv};
    case atlantis::asset_system::MaterialKind::LitTextured:
      return {&litTexturedVertexInputLayout, &litTexturedVertexSpirv, &litTexturedFragmentSpirv};
    case atlantis::asset_system::MaterialKind::PbrDirectLit:
      // Plan 0023 Milestone 5: replaces the Milestone 1 bootstrap
      // placeholder now that this function's own signature carries the
      // real PBR shader triple.
      // Plan 0029 Section P15 (ADR-0074): hasNormalMap selects between
      // the normal-map and plain PBR trio, orthogonally to
      // environmentEnabled's own None/Ibl selection.
      if (hasNormalMap) {
        if (environmentEnabled) {
          return {&pbrIblNormalMapVertexInputLayout, &pbrIblNormalMapVertexSpirv, &pbrIblNormalMapFragmentSpirv};
        }
        return {&pbrDirectLitNormalMapVertexInputLayout, &pbrDirectLitNormalMapVertexSpirv,
                &pbrDirectLitNormalMapFragmentSpirv};
      }
      if (environmentEnabled) return {&pbrIblVertexInputLayout, &pbrIblVertexSpirv, &pbrIblFragmentSpirv};
      return {&pbrDirectLitVertexInputLayout, &pbrDirectLitVertexSpirv, &pbrDirectLitFragmentSpirv};
    case atlantis::asset_system::MaterialKind::PbrClearcoat:
      // Plan 0035 Milestone 2 (ADR-0081/Spec 0035 Requirement 4):
      // IBL-only this round -- no direct-lit clearcoat shader exists,
      // so a PbrClearcoat material realized without an environment is a
      // real, disclosed configuration error, not silently handled by
      // falling back to some other kind's shader.
      ATLANTIS_CHECK_MSG(environmentEnabled,
                          "selectShaderPair(): MaterialKind::PbrClearcoat requires an environment this round "
                          "(Spec 0035's own IBL-only scope) -- no direct-lit clearcoat shader exists yet");
      if (hasNormalMap) {
        return {&pbrClearcoatIblNormalMapVertexInputLayout, &pbrClearcoatIblNormalMapVertexSpirv,
                &pbrClearcoatIblNormalMapFragmentSpirv};
      }
      return {&pbrClearcoatIblVertexInputLayout, &pbrClearcoatIblVertexSpirv, &pbrClearcoatIblFragmentSpirv};
    case atlantis::asset_system::MaterialKind::PbrSheen:
      // Plan 0035 Milestone 3 (ADR-0081/Spec 0035 Requirement 4):
      // IBL-only this round, mirroring PbrClearcoat's own identical gate
      // immediately above -- no direct-lit sheen shader exists yet.
      ATLANTIS_CHECK_MSG(environmentEnabled,
                          "selectShaderPair(): MaterialKind::PbrSheen requires an environment this round (Spec "
                          "0035's own IBL-only scope) -- no direct-lit sheen shader exists yet");
      if (hasNormalMap) {
        return {&pbrSheenIblNormalMapVertexInputLayout, &pbrSheenIblNormalMapVertexSpirv,
                &pbrSheenIblNormalMapFragmentSpirv};
      }
      return {&pbrSheenIblVertexInputLayout, &pbrSheenIblVertexSpirv, &pbrSheenIblFragmentSpirv};
    case atlantis::asset_system::MaterialKind::PbrAnisotropic:
      // Plan 0035 Milestone 4 (ADR-0081/Spec 0035 Requirement 4):
      // IBL-only this round, mirroring PbrClearcoat/PbrSheen's own
      // identical gate above -- no direct-lit anisotropic shader exists
      // yet.
      ATLANTIS_CHECK_MSG(environmentEnabled,
                          "selectShaderPair(): MaterialKind::PbrAnisotropic requires an environment this round "
                          "(Spec 0035's own IBL-only scope) -- no direct-lit anisotropic shader exists yet");
      if (hasNormalMap) {
        return {&pbrAnisotropicIblNormalMapVertexInputLayout, &pbrAnisotropicIblNormalMapVertexSpirv,
                &pbrAnisotropicIblNormalMapFragmentSpirv};
      }
      return {&pbrAnisotropicIblVertexInputLayout, &pbrAnisotropicIblVertexSpirv, &pbrAnisotropicIblFragmentSpirv};
    case atlantis::asset_system::MaterialKind::PbrTerrainSplat:
    case atlantis::asset_system::MaterialKind::PbrTerrainSplatArray:
      ATLANTIS_CHECK_MSG(false, "selectShaderPair(): PbrTerrainSplat/Array is resolved via TerrainSplatShaderSet");
      break;
  }
  ATLANTIS_CHECK_MSG(false, "selectShaderPair(): unreachable -- MaterialKind's own closed switch above is exhaustive");
  return {&unlitTexturedVertexInputLayout, &unlitTexturedVertexSpirv, &unlitTexturedFragmentSpirv};  // never reached
}

// Plan 0023 Milestone 5 (Spec 0023 D9's own Accepted Correction): the
// second, Renderer-facing closed-switch dispatch this Milestone adds --
// unlike selectShaderPair() above (which selects a Pipeline's own
// shader source), this one selects which push-constant PAYLOAD SHAPE a
// given MaterialKind's own Material expects, consumed by createMaterial()
// call sites below. No `default:` label, same C4062 protection as
// selectShaderPair().
[[nodiscard]] atlantis::renderer::MaterialPushConstantLayout pushConstantLayoutFor(
    atlantis::asset_system::MaterialKind kind) {
  switch (kind) {
    case atlantis::asset_system::MaterialKind::UnlitTextured:
    case atlantis::asset_system::MaterialKind::LitTextured:
      return atlantis::renderer::MaterialPushConstantLayout::ObjectToWorldOnly;
    case atlantis::asset_system::MaterialKind::PbrDirectLit:
      return atlantis::renderer::MaterialPushConstantLayout::PbrDirectLit;
    case atlantis::asset_system::MaterialKind::PbrClearcoat:
      return atlantis::renderer::MaterialPushConstantLayout::PbrClearcoat;
    case atlantis::asset_system::MaterialKind::PbrSheen:
      return atlantis::renderer::MaterialPushConstantLayout::PbrSheen;
    case atlantis::asset_system::MaterialKind::PbrAnisotropic:
      return atlantis::renderer::MaterialPushConstantLayout::PbrAnisotropic;
    case atlantis::asset_system::MaterialKind::PbrTerrainSplat:
      return atlantis::renderer::MaterialPushConstantLayout::PbrTerrainSplat;
    case atlantis::asset_system::MaterialKind::PbrTerrainSplatArray:
      return atlantis::renderer::MaterialPushConstantLayout::PbrTerrainSplatArray;
  }
  ATLANTIS_CHECK_MSG(false, "pushConstantLayoutFor(): unreachable -- MaterialKind's own closed switch above is exhaustive");
  return atlantis::renderer::MaterialPushConstantLayout::ObjectToWorldOnly;  // never reached
}

[[nodiscard]] std::size_t pushConstantSizeBytesFor(atlantis::asset_system::MaterialKind kind) {
  switch (kind) {
    case atlantis::asset_system::MaterialKind::UnlitTextured:
    case atlantis::asset_system::MaterialKind::LitTextured:
      return sizeof(float) * 16;
    // Plan 0041 Milestone 2 (Spec 0041 R5): every PBR size below grew by 16
    // with emissiveFactor (PbrSheen reaching the 128-byte guarantee
    // exactly). One of three hand-kept copies -- see
    // compile_and_validate.cpp's own note; Runtime may not include a
    // Renderer private header.
    case atlantis::asset_system::MaterialKind::PbrDirectLit:
      return 128;
    // Plan 0035 Milestone 2 (ADR-0081): PbrClearcoat's own independent
    // 96-byte layout (PbrClearcoatPushConstants,
    // src/renderer/src/pbr_clearcoat_push_constants.h) -- numerically
    // identical to PbrDirectLit's own 96 but a DIFFERENT struct shape
    // (objectToWorld/baseColorFactor/metallicFactor/roughnessFactor/
    // clearcoatFactor/clearcoatRoughness, no padding needed -- the
    // struct's own static_asserts confirm this), not a coincidence to
    // collapse into one case label.
    case atlantis::asset_system::MaterialKind::PbrClearcoat:
      return 112;
    // Plan 0035 Milestone 3 (ADR-0081): PbrSheen's own independent
    // 112-byte layout (PbrSheenPushConstants,
    // src/renderer/src/pbr_sheen_push_constants.h) -- NOT 96, unlike
    // PbrClearcoat above; sheenColor's own real vec3 alignment padding
    // (ADR-0081's own flagged "likely tipping point") pushes this
    // struct's own real, measured size wider, confirmed by that
    // struct's own static_asserts and by atlantis_shader_compiler's own
    // real Slang reflection of pbr_sheen_ibl.slang/
    // pbr_sheen_ibl_normal_map.slang (compile_and_validate.cpp), not
    // assumed here.
    case atlantis::asset_system::MaterialKind::PbrSheen:
      return 128;
    // Plan 0035 Milestone 4 (ADR-0081): PbrAnisotropic's own independent
    // 96-byte layout (PbrAnisotropicPushConstants,
    // src/renderer/src/pbr_anisotropic_push_constants.h) -- two plain
    // trailing scalars, no padding, same as PbrClearcoat above (NOT
    // PbrSheen's 112, which vec3 alignment forces wider) -- confirmed
    // by that struct's own static_asserts and by
    // atlantis_shader_compiler's own real Slang reflection of
    // pbr_anisotropic_ibl.slang/pbr_anisotropic_ibl_normal_map.slang
    // (compile_and_validate.cpp), not assumed here.
    case atlantis::asset_system::MaterialKind::PbrAnisotropic:
      return 112;
    case atlantis::asset_system::MaterialKind::PbrTerrainSplat:
    case atlantis::asset_system::MaterialKind::PbrTerrainSplatArray:
      return 128;
  }
  ATLANTIS_CHECK_MSG(false,
                      "pushConstantSizeBytesFor(): unreachable -- MaterialKind's own closed switch above is exhaustive");
  return sizeof(float) * 16;  // never reached
}

}  // namespace

atlantis::Result<RealizedMaterialCandidate, MaterialRealizationError> realizeOneMaterialCandidate(
    atlantis::rhi::Device& device, const atlantis::rhi::VertexInputLayout& unlitTexturedVertexInputLayout,
    const std::vector<std::uint32_t>& unlitTexturedVertexSpirv,
    const std::vector<std::uint32_t>& unlitTexturedFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& litTexturedVertexInputLayout,
    const std::vector<std::uint32_t>& litTexturedVertexSpirv,
    const std::vector<std::uint32_t>& litTexturedFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrDirectLitVertexInputLayout,
    const std::vector<std::uint32_t>& pbrDirectLitVertexSpirv,
    const std::vector<std::uint32_t>& pbrDirectLitFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrDirectLitNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrDirectLitNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrDirectLitNormalMapFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrIblNormalMapFragmentSpirv,
    // Plan 0035 Milestone 2 (ADR-0081): PbrClearcoat's own two IBL-lit
    // shader trios, inserted immediately after the existing
    // pbrIblNormalMap* trio -- selectShaderPair() (above) picks between
    // them via hasNormalMap, exactly like the PbrDirectLit quartet.
    const atlantis::rhi::VertexInputLayout& pbrClearcoatIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrClearcoatIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrClearcoatIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrClearcoatIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrClearcoatIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrClearcoatIblNormalMapFragmentSpirv,
    // Plan 0035 Milestone 3 (ADR-0081): PbrSheen's own two IBL-lit
    // shader trios, inserted immediately after the existing
    // pbrClearcoatIblNormalMap* trio -- selectShaderPair() (above) picks
    // between them via hasNormalMap, exactly like the PbrClearcoat pair.
    const atlantis::rhi::VertexInputLayout& pbrSheenIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrSheenIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrSheenIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrSheenIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrSheenIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrSheenIblNormalMapFragmentSpirv,
    // Plan 0035 Milestone 4 (ADR-0081): PbrAnisotropic's own two IBL-lit
    // shader trios, inserted immediately after the existing
    // pbrSheenIblNormalMap* trio -- IBL-only this round (Spec 0035's own
    // scope), no direct-lit anisotropic trio exists or is threaded here.
    const atlantis::rhi::VertexInputLayout& pbrAnisotropicIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrAnisotropicIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrAnisotropicIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrAnisotropicIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrAnisotropicIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrAnisotropicIblNormalMapFragmentSpirv, bool environmentEnabled,
    atlantis::asset_system::AssetId materialAssetId,
    const atlantis::asset_system::MaterialAssetData& materialData,
    const atlantis::asset_system::TextureAssetData& textureData,
    const atlantis::asset_system::TextureAssetData* normalMapTextureData,
    const atlantis::asset_system::TextureAssetData* emissiveTextureData,
    const std::unordered_map<atlantis::asset_system::AssetId, const atlantis::rhi::SampledTexture*>&
        effectiveSampledTextures,
    const atlantis::rhi::SampledTexture& defaultEmissiveTexture,
    const atlantis::asset_system::TextureAssetData* packedTextureData,
    const atlantis::asset_system::TextureAssetData* occlusionTextureData
#ifdef ATLANTIS_OPAQUE_PROBE
    , const std::vector<std::uint32_t>* opaqueRecordSpirv
#endif
    , const TerrainSplatShaderSet* terrainSplatShaders,
    const atlantis::asset_system::TextureAssetData* macroTintTextureData,
    const atlantis::asset_system::TextureAssetData* layerAlbedoHeightTextureData,
    const atlantis::asset_system::TextureAssetData* layerNormalTextureData,
    const atlantis::asset_system::TextureAssetData* layerArmTextureData,
    const atlantis::asset_system::TextureAssetData* splatWeight1TextureData
    ) {
  using ResultT = atlantis::Result<RealizedMaterialCandidate, MaterialRealizationError>;
  const bool hasNormalMap = materialData.normalMapTexture != 0;

  RealizedMaterialCandidate candidate;
  candidate.materialAssetId = materialAssetId;
  candidate.textureAssetId = materialData.textureAsset;

  const atlantis::rhi::SampledTexture* sampledTexturePtr = nullptr;
  const auto existing = effectiveSampledTextures.find(materialData.textureAsset);
  if (existing != effectiveSampledTextures.end()) {
    // D10 dedup: already realized, either persistently or earlier this
    // same frame -- reuse its own real pointer, no new upload.
    sampledTexturePtr = existing->second;
  } else {
    if (const auto error = createBaseColorUpload(device, textureData, candidate)) return ResultT::Err(*error);
    sampledTexturePtr = candidate.newSampledTexture.get();
  }

  // Plan 0029 Section P15 (ADR-0074): the identical dedup-then-create
  // sequence as the base-color texture above, keyed by
  // materialData.normalMapTexture -- skipped entirely (normalMapTexturePtr
  // stays null) when this material declares no normal map.
  const atlantis::rhi::SampledTexture* normalMapTexturePtr = nullptr;
  if (hasNormalMap) {
    ATLANTIS_CHECK_MSG(normalMapTextureData != nullptr,
                        "realizeOneMaterialCandidate(): a material declaring normalMapTexture must be called with "
                        "its own normalMapTextureData already resolved by the caller");
    candidate.normalMapTextureAssetId = materialData.normalMapTexture;
    const auto existingNormalMap = effectiveSampledTextures.find(materialData.normalMapTexture);
    if (existingNormalMap != effectiveSampledTextures.end()) {
      normalMapTexturePtr = existingNormalMap->second;
    } else {
      auto normalMapTextureResult = device.createSampledTexture(SampledTextureCreateParams{
          .extent = Extent2D{normalMapTextureData->width, normalMapTextureData->height},
          .format = toSampledTextureFormat(normalMapTextureData->colorSpace, normalMapTextureData->layout),
          .mipLevelCount = normalMapTextureData->mipCount,
          .debugName = ATL_DEBUG_NAME("texture:" + atlantis::asset_system::toHexString(materialData.normalMapTexture))});
      if (normalMapTextureResult.isErr()) return ResultT::Err(MaterialRealizationError::SampledTextureCreateFailed);
      candidate.newNormalMapTexture = std::move(normalMapTextureResult.value());

      const std::size_t normalMapStagingBytes = normalMapTextureData->pixelBytes.size();
      auto normalMapStagingResult =
          device.createBuffer({.purpose = BufferPurpose::Staging,
                               .sizeBytes = normalMapStagingBytes,
                               .debugName = ATL_DEBUG_NAME("staging:texture:" + atlantis::asset_system::toHexString(materialData.normalMapTexture))});
      if (normalMapStagingResult.isErr()) return ResultT::Err(MaterialRealizationError::StagingBufferCreateFailed);
      std::memcpy(normalMapStagingResult.value()->mappedData(), normalMapTextureData->pixelBytes.data(),
                  normalMapStagingBytes);
      candidate.normalMapStagingBuffer = std::move(normalMapStagingResult.value());
      candidate.normalMapUploadRegions = textureUploadRegions(*normalMapTextureData);

      normalMapTexturePtr = candidate.newNormalMapTexture.get();
    }
  }

  // Plan 0046 Milestone 1 (ADR-0096): the emissive texture, the same
  // dedup-then-create sequence again -- also deduplicated against this
  // candidate's own base-colour/normal-map textures (a material may name
  // one texture for two slots). A PBR material naming none binds the
  // caller's default; the non-PBR kinds bind nothing (their shaders
  // declare no emissive slot).
  const bool isPbrKind = materialData.kind == atlantis::asset_system::MaterialKind::PbrDirectLit ||
                         materialData.kind == atlantis::asset_system::MaterialKind::PbrClearcoat ||
                         materialData.kind == atlantis::asset_system::MaterialKind::PbrSheen ||
                         materialData.kind == atlantis::asset_system::MaterialKind::PbrAnisotropic;
  const atlantis::rhi::SampledTexture* emissiveTexturePtr = isPbrKind ? &defaultEmissiveTexture : nullptr;
  if (materialData.emissiveTexture != 0) {
    ATLANTIS_CHECK_MSG(isPbrKind, "realizeOneMaterialCandidate(): only a PBR material may name an emissive texture");
    ATLANTIS_CHECK_MSG(emissiveTextureData != nullptr,
                        "realizeOneMaterialCandidate(): a material declaring emissiveTexture must be called with "
                        "its own emissiveTextureData already resolved by the caller");
    candidate.emissiveTextureAssetId = materialData.emissiveTexture;
    const auto existingEmissive = effectiveSampledTextures.find(materialData.emissiveTexture);
    if (existingEmissive != effectiveSampledTextures.end()) {
      emissiveTexturePtr = existingEmissive->second;
    } else if (materialData.emissiveTexture == materialData.textureAsset) {
      emissiveTexturePtr = sampledTexturePtr;
    } else if (hasNormalMap && materialData.emissiveTexture == materialData.normalMapTexture) {
      emissiveTexturePtr = normalMapTexturePtr;
    } else {
      auto emissiveTextureResult = device.createSampledTexture(SampledTextureCreateParams{
          .extent = Extent2D{emissiveTextureData->width, emissiveTextureData->height},
          .format = toSampledTextureFormat(emissiveTextureData->colorSpace, emissiveTextureData->layout),
          .mipLevelCount = emissiveTextureData->mipCount,
          .debugName = ATL_DEBUG_NAME("texture:" + atlantis::asset_system::toHexString(materialData.emissiveTexture))});
      if (emissiveTextureResult.isErr()) return ResultT::Err(MaterialRealizationError::SampledTextureCreateFailed);
      candidate.newEmissiveTexture = std::move(emissiveTextureResult.value());

      const std::size_t emissiveStagingBytes = emissiveTextureData->pixelBytes.size();
      auto emissiveStagingResult =
          device.createBuffer({.purpose = BufferPurpose::Staging,
                               .sizeBytes = emissiveStagingBytes,
                               .debugName = ATL_DEBUG_NAME("staging:texture:" + atlantis::asset_system::toHexString(materialData.emissiveTexture))});
      if (emissiveStagingResult.isErr()) return ResultT::Err(MaterialRealizationError::StagingBufferCreateFailed);
      std::memcpy(emissiveStagingResult.value()->mappedData(), emissiveTextureData->pixelBytes.data(),
                  emissiveStagingBytes);
      candidate.emissiveStagingBuffer = std::move(emissiveStagingResult.value());
      candidate.emissiveUploadRegions = textureUploadRegions(*emissiveTextureData);

      emissiveTexturePtr = candidate.newEmissiveTexture.get();
    }
  }

  // Spec 0045 R5 / ADR-0093 Decision 4, ruling O4: maxLod reaches the
  // deepest level of the textures this sampler serves (the created
  // resources are the authority, deduplicated ones included); mipFilter
  // follows filter only when there is a level to filter towards. A
  // material whose textures are all single-mip gets maxLod 0 and
  // MipFilter::Nearest -- today's sampler, field for field.
  std::uint32_t deepestMipLevel = sampledTexturePtr->mipLevelCount() - 1;
  if (normalMapTexturePtr != nullptr) {
    deepestMipLevel = std::max(deepestMipLevel, normalMapTexturePtr->mipLevelCount() - 1);
  }
  // Plan 0046 P3: the emissive texture joins; the 1x1 default adds 0.
  if (emissiveTexturePtr != nullptr) {
    deepestMipLevel = std::max(deepestMipLevel, emissiveTexturePtr->mipLevelCount() - 1);
  }
  const auto loadMap = [&](const auto& data, auto id, auto& newTexture, auto& staging,
                           auto& regions, const atlantis::rhi::SampledTexture*& texture)
      -> std::optional<MaterialRealizationError> {
    if (!data) return {};
    ATLANTIS_CHECK(id);
    if (id == materialData.textureAsset) {
      texture = sampledTexturePtr;
      return {};
    }
    const auto existing = effectiveSampledTextures.find(id);
    if (existing != effectiveSampledTextures.end()) {
      texture = existing->second;
      return {};
    }
    RealizedMaterialCandidate upload;
    upload.textureAssetId = id;
    if (const auto error = createBaseColorUpload(device, *data, upload)) return error;
    newTexture = std::move(upload.newSampledTexture);
    staging = std::move(upload.stagingBuffer);
    regions = std::move(upload.uploadRegions);
    texture = newTexture.get();
    return {};
  };

  std::optional<atlantis::renderer::TerrainSplatBinding> terrainSplatBinding;
  std::optional<atlantis::renderer::TerrainSplatArrayBinding> terrainSplatArrayBinding;
  if (materialData.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplatArray) {
    if (!macroTintTextureData || !layerAlbedoHeightTextureData || !layerNormalTextureData || !layerArmTextureData) {
      return ResultT::Err(MaterialRealizationError::MaterialCreateFailed);
    }
    const atlantis::rhi::SampledTexture* weight1Ptr = &defaultEmissiveTexture;
    if (materialData.splatWeightMap1 != 0) {
      if (!splatWeight1TextureData) return ResultT::Err(MaterialRealizationError::MaterialCreateFailed);
      candidate.splatWeight1TextureAssetId = materialData.splatWeightMap1;
      if (candidate.splatWeight1TextureAssetId == candidate.textureAssetId) {
        weight1Ptr = sampledTexturePtr;
      } else if (const auto err = loadMap(splatWeight1TextureData, candidate.splatWeight1TextureAssetId,
                                          candidate.newSplatWeight1Texture, candidate.splatWeight1StagingBuffer,
                                          candidate.splatWeight1UploadRegions, weight1Ptr)) {
        return ResultT::Err(*err);
      }
    }
    const atlantis::rhi::SampledTexture* macroPtr = nullptr;
    const atlantis::rhi::SampledTexture* albedoHeightPtr = nullptr;
    const atlantis::rhi::SampledTexture* normalArrayPtr = nullptr;
    const atlantis::rhi::SampledTexture* armArrayPtr = nullptr;
    candidate.macroTintTextureAssetId = materialData.macroTintMap;
    candidate.layerAlbedoHeightTextureAssetId = materialData.layerAlbedoHeightArray;
    candidate.layerNormalTextureAssetId = materialData.layerNormalArray;
    candidate.layerArmTextureAssetId = materialData.layerArmArray;
    if (const auto err = loadMap(macroTintTextureData, candidate.macroTintTextureAssetId, candidate.newMacroTintTexture,
                                 candidate.macroTintStagingBuffer, candidate.macroTintUploadRegions, macroPtr)) {
      return ResultT::Err(*err);
    }
    if (const auto err = loadMap(layerAlbedoHeightTextureData, candidate.layerAlbedoHeightTextureAssetId,
                                 candidate.newLayerAlbedoHeightTexture, candidate.layerAlbedoHeightStagingBuffer,
                                 candidate.layerAlbedoHeightUploadRegions, albedoHeightPtr)) {
      return ResultT::Err(*err);
    }
    if (const auto err = loadMap(layerNormalTextureData, candidate.layerNormalTextureAssetId,
                                 candidate.newLayerNormalTexture, candidate.layerNormalStagingBuffer,
                                 candidate.layerNormalUploadRegions, normalArrayPtr)) {
      return ResultT::Err(*err);
    }
    if (const auto err = loadMap(layerArmTextureData, candidate.layerArmTextureAssetId, candidate.newLayerArmTexture,
                                 candidate.layerArmStagingBuffer, candidate.layerArmUploadRegions, armArrayPtr)) {
      return ResultT::Err(*err);
    }
    deepestMipLevel = std::max({deepestMipLevel, weight1Ptr->mipLevelCount() - 1, macroPtr->mipLevelCount() - 1,
                                albedoHeightPtr->mipLevelCount() - 1, normalArrayPtr->mipLevelCount() - 1,
                                armArrayPtr->mipLevelCount() - 1});
    const std::uint32_t rawLayerCount = static_cast<std::uint32_t>(materialData.layerCount);
    const std::uint32_t effectiveLayers =
        materialData.splatWeightMap1 == 0 ? std::min(rawLayerCount, 4u) : rawLayerCount;
    terrainSplatArrayBinding.emplace(atlantis::renderer::TerrainSplatArrayBinding{
        .splatWeightMap1 = weight1Ptr,
        .macroTintMap = macroPtr,
        .layerAlbedoHeightArray = albedoHeightPtr,
        .layerNormalArray = normalArrayPtr,
        .layerArmArray = armArrayPtr,
        .layerTiling = {materialData.layerTiling[0], materialData.layerTiling[1], materialData.layerTiling[2],
                        materialData.layerTiling[3], materialData.layerTilingHigh[0], materialData.layerTilingHigh[1],
                        materialData.layerTilingHigh[2], materialData.layerTilingHigh[3]},
        .layerCount = effectiveLayers,
        .heightContrast = materialData.heightContrast,
        .macroStrength = materialData.macroStrength,
        .normalStrength = materialData.normalStrength,
        .antiTileStrength = materialData.antiTileStrength,
        .slopeTriplanarStrength = materialData.slopeTriplanarStrength,
        .slopeTriplanarThreshold = materialData.slopeTriplanarThreshold,
        .slopeLayerIndex = std::min(static_cast<std::uint32_t>(materialData.slopeLayerIndex), effectiveLayers - 1u),
        .meshUvTiling = materialData.tilingSpace == atlantis::asset_system::MaterialTerrainTilingSpace::MeshUv,
    });
  }
  if (materialData.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplat) {
    if (!macroTintTextureData || !layerAlbedoHeightTextureData || !layerNormalTextureData || !layerArmTextureData) {
      return ResultT::Err(MaterialRealizationError::MaterialCreateFailed);
    }
    const atlantis::rhi::SampledTexture* macroPtr = nullptr;
    const atlantis::rhi::SampledTexture* albedoHeightPtr = nullptr;
    const atlantis::rhi::SampledTexture* normalAtlasPtr = nullptr;
    const atlantis::rhi::SampledTexture* armAtlasPtr = nullptr;
    candidate.macroTintTextureAssetId = materialData.macroTintMap;
    candidate.layerAlbedoHeightTextureAssetId = materialData.layerAlbedoHeightAtlas;
    candidate.layerNormalTextureAssetId = materialData.layerNormalAtlas;
    candidate.layerArmTextureAssetId = materialData.layerArmAtlas;
    if (const auto err = loadMap(macroTintTextureData, candidate.macroTintTextureAssetId, candidate.newMacroTintTexture,
                                 candidate.macroTintStagingBuffer, candidate.macroTintUploadRegions, macroPtr)) {
      return ResultT::Err(*err);
    }
    if (candidate.layerAlbedoHeightTextureAssetId == candidate.macroTintTextureAssetId) {
      albedoHeightPtr = macroPtr;
    } else if (const auto err = loadMap(layerAlbedoHeightTextureData, candidate.layerAlbedoHeightTextureAssetId,
                                        candidate.newLayerAlbedoHeightTexture, candidate.layerAlbedoHeightStagingBuffer,
                                        candidate.layerAlbedoHeightUploadRegions, albedoHeightPtr)) {
      return ResultT::Err(*err);
    }
    if (candidate.layerNormalTextureAssetId == candidate.macroTintTextureAssetId) {
      normalAtlasPtr = macroPtr;
    } else if (candidate.layerNormalTextureAssetId == candidate.layerAlbedoHeightTextureAssetId) {
      normalAtlasPtr = albedoHeightPtr;
    } else if (const auto err = loadMap(layerNormalTextureData, candidate.layerNormalTextureAssetId,
                                        candidate.newLayerNormalTexture, candidate.layerNormalStagingBuffer,
                                        candidate.layerNormalUploadRegions, normalAtlasPtr)) {
      return ResultT::Err(*err);
    }
    if (candidate.layerArmTextureAssetId == candidate.macroTintTextureAssetId) {
      armAtlasPtr = macroPtr;
    } else if (candidate.layerArmTextureAssetId == candidate.layerAlbedoHeightTextureAssetId) {
      armAtlasPtr = albedoHeightPtr;
    } else if (candidate.layerArmTextureAssetId == candidate.layerNormalTextureAssetId) {
      armAtlasPtr = normalAtlasPtr;
    } else if (const auto err = loadMap(layerArmTextureData, candidate.layerArmTextureAssetId,
                                        candidate.newLayerArmTexture, candidate.layerArmStagingBuffer,
                                        candidate.layerArmUploadRegions, armAtlasPtr)) {
      return ResultT::Err(*err);
    }
    deepestMipLevel = std::max({deepestMipLevel, macroPtr->mipLevelCount() - 1, albedoHeightPtr->mipLevelCount() - 1,
                                normalAtlasPtr->mipLevelCount() - 1, armAtlasPtr->mipLevelCount() - 1});
    terrainSplatBinding.emplace(atlantis::renderer::TerrainSplatBinding{
        .macroTintMap = macroPtr,
        .layerAlbedoHeightAtlas = albedoHeightPtr,
        .layerNormalAtlas = normalAtlasPtr,
        .layerArmAtlas = armAtlasPtr,
        .layerTiling = {materialData.layerTiling[0], materialData.layerTiling[1], materialData.layerTiling[2],
                        materialData.layerTiling[3]},
        .heightContrast = materialData.heightContrast,
        .macroStrength = materialData.macroStrength,
        .normalStrength = materialData.normalStrength,
        .meshUvTiling = materialData.tilingSpace == atlantis::asset_system::MaterialTerrainTilingSpace::MeshUv,
    });
  }

  auto samplerResult = createMaterialSampler(device, materialData, candidate, deepestMipLevel);
  if (samplerResult.isErr()) return ResultT::Err(MaterialRealizationError::SamplerCreateFailed);
  candidate.sampler = std::move(samplerResult.value());

  const atlantis::rhi::SampledTexture* packedTexture = nullptr;
  const atlantis::rhi::SampledTexture* occlusionTexture = nullptr;
  candidate.packedTextureAssetId = materialData.metallicRoughnessMap;
  candidate.occlusionTextureAssetId = materialData.occlusionMap;
  if (const auto error = loadMap(packedTextureData, candidate.packedTextureAssetId, candidate.newPackedTexture,
                                candidate.packedStagingBuffer, candidate.packedUploadRegions, packedTexture))
    return ResultT::Err(*error);
  if (occlusionTextureData && packedTexture && candidate.occlusionTextureAssetId == candidate.packedTextureAssetId) {
    // Spec 0288 / ADR 0325: shared packed ARM/ORM texture uploads once and binds to both slots.
    occlusionTexture = packedTexture;
  } else if (const auto error = loadMap(occlusionTextureData, candidate.occlusionTextureAssetId,
                                        candidate.newOcclusionTexture, candidate.occlusionStagingBuffer,
                                        candidate.occlusionUploadRegions, occlusionTexture)) {
    return ResultT::Err(*error);
  }
  if (environmentEnabled && packedTexture && !occlusionTexture &&
      materialData.kind == atlantis::asset_system::MaterialKind::PbrDirectLit) {
    // Spec 0288 / ADR 0325: bind the existing 1x1 white defaultEmissiveTexture (r = 1.0) as neutral AO
    // for MR-only IBL materials so existing occlusion_packed / deferred records_6|7 shaders serve
    // all passes with zero new shader variants.
    occlusionTexture = &defaultEmissiveTexture;
  }

  ShaderPairRef shaderPair{};
  if (materialData.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplat) {
    const std::vector<std::uint32_t>* chosenFrag =
        terrainSplatShaders
            ? (environmentEnabled ? terrainSplatShaders->iblFragmentSpirv : terrainSplatShaders->directLitFragmentSpirv)
            : nullptr;
    if (!terrainSplatShaders || !terrainSplatShaders->vertexInputLayout || !terrainSplatShaders->vertexSpirv ||
        terrainSplatShaders->vertexSpirv->empty() || !chosenFrag || chosenFrag->empty()) {
      return ResultT::Err(MaterialRealizationError::MaterialCreateFailed);
    }
    shaderPair = {terrainSplatShaders->vertexInputLayout, terrainSplatShaders->vertexSpirv, chosenFrag};
  } else if (materialData.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplatArray) {
    const std::vector<std::uint32_t>* chosenFrag =
        terrainSplatShaders ? (environmentEnabled ? terrainSplatShaders->arrayIblFragmentSpirv
                                                  : terrainSplatShaders->arrayDirectLitFragmentSpirv)
                            : nullptr;
    if (!terrainSplatShaders || !terrainSplatShaders->arrayVertexInputLayout || !terrainSplatShaders->arrayVertexSpirv ||
        terrainSplatShaders->arrayVertexSpirv->empty() || !chosenFrag || chosenFrag->empty()) {
      return ResultT::Err(MaterialRealizationError::MaterialCreateFailed);
    }
    shaderPair = {terrainSplatShaders->arrayVertexInputLayout, terrainSplatShaders->arrayVertexSpirv, chosenFrag};
  } else {
    shaderPair =
        selectShaderPair(materialData.kind, unlitTexturedVertexInputLayout, unlitTexturedVertexSpirv,
                          unlitTexturedFragmentSpirv, litTexturedVertexInputLayout, litTexturedVertexSpirv,
                          litTexturedFragmentSpirv, pbrDirectLitVertexInputLayout, pbrDirectLitVertexSpirv,
                          pbrDirectLitFragmentSpirv, pbrIblVertexInputLayout, pbrIblVertexSpirv, pbrIblFragmentSpirv,
                          pbrDirectLitNormalMapVertexInputLayout, pbrDirectLitNormalMapVertexSpirv,
                          pbrDirectLitNormalMapFragmentSpirv, pbrIblNormalMapVertexInputLayout,
                          pbrIblNormalMapVertexSpirv, pbrIblNormalMapFragmentSpirv, pbrClearcoatIblVertexInputLayout,
                          pbrClearcoatIblVertexSpirv, pbrClearcoatIblFragmentSpirv,
                          pbrClearcoatIblNormalMapVertexInputLayout, pbrClearcoatIblNormalMapVertexSpirv,
                          pbrClearcoatIblNormalMapFragmentSpirv, pbrSheenIblVertexInputLayout, pbrSheenIblVertexSpirv,
                          pbrSheenIblFragmentSpirv, pbrSheenIblNormalMapVertexInputLayout,
                          pbrSheenIblNormalMapVertexSpirv, pbrSheenIblNormalMapFragmentSpirv,
                          pbrAnisotropicIblVertexInputLayout, pbrAnisotropicIblVertexSpirv,
                          pbrAnisotropicIblFragmentSpirv, pbrAnisotropicIblNormalMapVertexInputLayout,
                          pbrAnisotropicIblNormalMapVertexSpirv, pbrAnisotropicIblNormalMapFragmentSpirv,
                          environmentEnabled, hasNormalMap);
  }
  // Plan 0023 Milestone 5: pushConstantSizeBytes/pushConstantLayout are
  // 96/PbrDirectLit only for that kind (every other kind keeps today's
  // 64/ObjectToWorldOnly, unchanged); materialData's three PBR fields
  // (defaulted to {1,1,1,1}/1.0f/1.0f for every non-PBR kind since
  // Milestone 1) are forwarded to createMaterial() unconditionally --
  // harmless for a kind whose own Renderer-side switch (renderer.cpp)
  // never reads them.
  const AlphaModeRealization alphaRealization = alphaModeRealizationFor(materialData.alphaMode);
  const auto* fragmentSpirv = shaderPair.fragmentSpirv;
  auto samplerCount = sampledTextureBindingCountFor(materialData.kind, environmentEnabled, hasNormalMap) +
      (packedTexture ? 1u : 0u) + (occlusionTexture ? 1u : 0u);
  auto colorLayout = atlantis::rhi::ColorAttachmentLayout::Default;
#ifdef ATLANTIS_OPAQUE_PROBE
  // Use the recorded material's own persistent descriptor set in the probe.
  // The opaque Deferred arm never uses the corresponding Forward pipeline.
  if (opaqueRecordSpirv) {
    fragmentSpirv = opaqueRecordSpirv;
    samplerCount = 2 + hasNormalMap + (packedTexture != nullptr) + (occlusionTexture != nullptr);
    colorLayout = atlantis::rhi::ColorAttachmentLayout::ThreeHdr;
  }
#endif
  std::array<atlantis::rhi::SpecializationConstant, 1> fragmentSpecConstants{};
  std::span<const atlantis::rhi::SpecializationConstant> fragmentSpecSpan{};
  if (alphaRealization.premultiplyDiffuseAlpha && colorLayout == atlantis::rhi::ColorAttachmentLayout::Default) {
    fragmentSpecConstants[0] = atlantis::rhi::SpecializationConstant{.constantId = 1U, .value = 1U};
    fragmentSpecSpan = fragmentSpecConstants;
  }
  auto materialResult = createMaterial(
      device,
      {.vertexShader = {.spirvWords = shaderPair.vertexSpirv->data(), .wordCount = shaderPair.vertexSpirv->size()},
       .fragmentShader = {.spirvWords = fragmentSpirv->data(), .wordCount = fragmentSpirv->size()},
       .vertexInputLayout = *shaderPair.vertexInputLayout,
       // Plan 0024 Milestone 6 (ADR-0068 D-1/D-3): every geometry
       // Pipeline now renders into the fixed HDR intermediate, never
       // the caller's real, final Format -- M1's retyped colorFormat
       // (std::variant<Format, HdrFormat>) accepts this directly.
       .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
       .depthFormat = DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = pushConstantSizeBytesFor(materialData.kind),
       .sampledTextureBindingCount = samplerCount,
       // Plan 0042 Milestone 1 (ADR-0090 Decisions 1/3); ADR 0258 D1/D3.
       .depthWriteEnabled = alphaRealization.depthWriteEnabled,
       .colorBlendMode = alphaRealization.colorBlendMode,
       .cullMode = alphaRealization.cullMode,
       .colorAttachmentLayout = colorLayout,
       .fragmentSpecializationConstants = fragmentSpecSpan,
       .debugName = ATL_DEBUG_NAME("pipeline:material:" + atlantis::asset_system::toHexString(materialAssetId))},
      sampledTexturePtr, candidate.sampler.get(), pushConstantLayoutFor(materialData.kind),
      {materialData.baseColorFactor[0], materialData.baseColorFactor[1], materialData.baseColorFactor[2],
       materialData.baseColorFactor[3]},
      materialData.metallicFactor, materialData.roughnessFactor,
      // Plan 0035 Milestone 2 (ADR-0081), widened by Milestones 3/4:
      // PbrClearcoat, PbrSheen, and PbrAnisotropic are all IBL-only this
      // round (Spec 0035's own scope, enforced above by
      // selectShaderPair()'s own ATLANTIS_CHECK), so all are Ibl-bound
      // exactly like PbrDirectLit's own existing condition -- all four
      // kinds share the identical "environment-bound iff this kind AND
      // environmentEnabled" shape, not collapsed into one shared check
      // since a future direct-lit variant of any would need to diverge
      // here.
      (materialData.kind == atlantis::asset_system::MaterialKind::PbrDirectLit ||
       materialData.kind == atlantis::asset_system::MaterialKind::PbrClearcoat ||
       materialData.kind == atlantis::asset_system::MaterialKind::PbrSheen ||
       materialData.kind == atlantis::asset_system::MaterialKind::PbrAnisotropic ||
       materialData.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplat ||
       materialData.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplatArray) &&
              environmentEnabled
          ? atlantis::renderer::MaterialEnvironmentBinding::Ibl
          : atlantis::renderer::MaterialEnvironmentBinding::None,
      normalMapTexturePtr, materialData.clearcoatFactor, materialData.clearcoatRoughness,
      {materialData.sheenColor[0], materialData.sheenColor[1], materialData.sheenColor[2]},
      materialData.sheenRoughness, materialData.anisotropyFactor, materialData.anisotropyRotation,
      {materialData.emissiveFactor[0], materialData.emissiveFactor[1], materialData.emissiveFactor[2]},
      alphaRealization.rendererAlphaMode,
      // Plan 0042 Milestone 2 (Spec 0042 R6): pushed as 0 unless Mask, so
      // Opaque/Blend never discard.
      materialData.alphaMode == atlantis::asset_system::MaterialAlphaMode::Mask ? materialData.alphaCutoff : 0.0f,
      emissiveTexturePtr, packedTexture, occlusionTexture,
      materialData.mirrorBackfaceNormal == atlantis::asset_system::MirrorBackfaceSwitch::On,
      std::move(terrainSplatBinding), std::move(terrainSplatArrayBinding));
  if (materialResult.isErr()) return ResultT::Err(MaterialRealizationError::MaterialCreateFailed);
  candidate.material = std::make_unique<atlantis::renderer::Material>(std::move(materialResult.value()));
  if (materialData.kind == atlantis::asset_system::MaterialKind::LitTextured) candidate.material->setLitTextured();

  return ResultT::Ok(std::move(candidate));
}

std::vector<atlantis::asset_system::AssetId> computePendingMaterialIds(
    const std::vector<atlantis::asset_system::AssetId>& referencedIds,
    const std::vector<atlantis::asset_system::AssetId>& alreadyRealizedIds) {
  std::vector<atlantis::asset_system::AssetId> pending;
  for (atlantis::asset_system::AssetId id : referencedIds) {
    if (std::find(alreadyRealizedIds.begin(), alreadyRealizedIds.end(), id) == alreadyRealizedIds.end()) {
      pending.push_back(id);
    }
  }
  return pending;
}

std::unordered_map<atlantis::asset_system::AssetId, RealizedMaterialCandidate> realizePendingMaterials(
    atlantis::rhi::Device& device, atlantis::rhi::CommandList& commandList,
    const atlantis::rhi::VertexInputLayout& unlitTexturedVertexInputLayout,
    const std::vector<std::uint32_t>& unlitTexturedVertexSpirv,
    const std::vector<std::uint32_t>& unlitTexturedFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& litTexturedVertexInputLayout,
    const std::vector<std::uint32_t>& litTexturedVertexSpirv,
    const std::vector<std::uint32_t>& litTexturedFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrDirectLitVertexInputLayout,
    const std::vector<std::uint32_t>& pbrDirectLitVertexSpirv,
    const std::vector<std::uint32_t>& pbrDirectLitFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrDirectLitNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrDirectLitNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrDirectLitNormalMapFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrIblNormalMapFragmentSpirv,
    // Plan 0035 Milestone 2 (ADR-0081): identical insertion point and
    // threading as realizeOneMaterialCandidate()'s own two new trios.
    const atlantis::rhi::VertexInputLayout& pbrClearcoatIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrClearcoatIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrClearcoatIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrClearcoatIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrClearcoatIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrClearcoatIblNormalMapFragmentSpirv,
    // Plan 0035 Milestone 3 (ADR-0081): identical insertion point and
    // threading as realizeOneMaterialCandidate()'s own two new trios.
    const atlantis::rhi::VertexInputLayout& pbrSheenIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrSheenIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrSheenIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrSheenIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrSheenIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrSheenIblNormalMapFragmentSpirv,
    // Plan 0035 Milestone 4 (ADR-0081): identical insertion point and
    // threading as realizeOneMaterialCandidate()'s own two new trios.
    const atlantis::rhi::VertexInputLayout& pbrAnisotropicIblVertexInputLayout,
    const std::vector<std::uint32_t>& pbrAnisotropicIblVertexSpirv,
    const std::vector<std::uint32_t>& pbrAnisotropicIblFragmentSpirv,
    const atlantis::rhi::VertexInputLayout& pbrAnisotropicIblNormalMapVertexInputLayout,
    const std::vector<std::uint32_t>& pbrAnisotropicIblNormalMapVertexSpirv,
    const std::vector<std::uint32_t>& pbrAnisotropicIblNormalMapFragmentSpirv, bool environmentEnabled,
    const std::vector<atlantis::asset_system::AssetId>& pendingIds,
    const std::unordered_map<atlantis::asset_system::AssetId, std::unique_ptr<atlantis::rhi::SampledTexture>>&
        sampledTextureResourceMap,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData>&
        materialDataMap,
    const std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData>&
        textureDataMap,
    const atlantis::rhi::SampledTexture& defaultEmissiveTexture,
    const std::vector<std::uint32_t>& packedFragmentSpirv,
    const std::vector<std::uint32_t>& packedNormalFragmentSpirv,
    const std::vector<std::uint32_t>& occlusionFragmentSpirv,
    const std::vector<std::uint32_t>& occlusionPackedFragmentSpirv,
    const std::vector<std::uint32_t>& occlusionNormalFragmentSpirv,
    const std::vector<std::uint32_t>& occlusionNormalPackedFragmentSpirv
#ifdef ATLANTIS_OPAQUE_PROBE
    , const std::array<std::vector<std::uint32_t>, 8>* opaqueRecordShaders
#endif
    , const TerrainSplatShaderSet* terrainSplatShaders
    ) {
  namespace render_graph = atlantis::render_graph;

  // Seeded from the persistent map; extended below with each new
  // candidate's own texture as it succeeds, so a second material
  // realized later in this SAME pendingIds pass that names the same
  // texture also dedups against it, not just against
  // sampledTextureResourceMap_'s own pre-frame state (Human Review
  // Approval item 3).
  std::unordered_map<atlantis::asset_system::AssetId, const atlantis::rhi::SampledTexture*> effectiveSampledTextures;
  for (const auto& [id, texture] : sampledTextureResourceMap) effectiveSampledTextures.emplace(id, texture.get());

  std::unordered_map<atlantis::asset_system::AssetId, RealizedMaterialCandidate> realized;
  render_graph::RenderGraphBuilder uploadBuilder;
  // Plan 0029 Section P15: a candidate may now record up to two upload
  // passes (base color and normal map), so upload bookkeeping tracks
  // the uploaded SampledTexture pointers directly, in the exact order
  // their own buildTextureUploadPass() calls below declare them -- the
  // order resourceAt() must be indexed in -- rather than one material
  // AssetId per upload as before.
  std::vector<atlantis::rhi::SampledTexture*> uploadedTextures;

  for (atlantis::asset_system::AssetId id : pendingIds) {
    const auto materialIt = materialDataMap.find(id);
    ATLANTIS_CHECK_MSG(materialIt != materialDataMap.end(),
                        "realizePendingMaterials(): pendingIds must only ever name AssetIds Phase 1 already loaded "
                        "into materialDataMap");
    const auto textureIt = textureDataMap.find(materialIt->second.textureAsset);
    ATLANTIS_CHECK_MSG(textureIt != textureDataMap.end(),
                        "realizePendingMaterials(): a material's own textureAsset must already be loaded into "
                        "textureDataMap by Phase 1");
    const atlantis::asset_system::TextureAssetData* normalMapTextureData = nullptr;
    if (materialIt->second.normalMapTexture != 0) {
      const auto normalMapTextureIt = textureDataMap.find(materialIt->second.normalMapTexture);
      ATLANTIS_CHECK_MSG(normalMapTextureIt != textureDataMap.end(),
                          "realizePendingMaterials(): a material's own normalMapTexture must already be loaded "
                          "into textureDataMap by Phase 1");
      normalMapTextureData = &normalMapTextureIt->second;
    }
    // Plan 0046 Milestone 1 (ADR-0096): resolved exactly like the normal map.
    const atlantis::asset_system::TextureAssetData* emissiveTextureData = nullptr;
    if (materialIt->second.emissiveTexture != 0) {
      const auto emissiveTextureIt = textureDataMap.find(materialIt->second.emissiveTexture);
      ATLANTIS_CHECK_MSG(emissiveTextureIt != textureDataMap.end(),
                          "realizePendingMaterials(): a material's own emissiveTexture must already be loaded into "
                          "textureDataMap by Phase 1");
      emissiveTextureData = &emissiveTextureIt->second;
    }

    const auto aoId = materialIt->second.occlusionMap;
    const auto* aoData = environmentEnabled && aoId ? &textureDataMap.at(aoId) : nullptr;
    const auto packedId = materialIt->second.metallicRoughnessMap;
    const auto* packedData = packedId ? &textureDataMap.at(packedId) : nullptr;
    const auto& neutralAoPackedFrag =
        normalMapTextureData ? occlusionNormalPackedFragmentSpirv : occlusionPackedFragmentSpirv;
    const bool useNeutralAo = environmentEnabled && packedData != nullptr && aoData == nullptr &&
                              materialIt->second.kind == atlantis::asset_system::MaterialKind::PbrDirectLit &&
                              !neutralAoPackedFrag.empty();
    const bool hasOcclusion = aoData != nullptr || useNeutralAo;
    const bool ibl = environmentEnabled && (!packedData || hasOcclusion);
    const auto& iblFragment = hasOcclusion
        ? (packedData ? occlusionPackedFragmentSpirv : occlusionFragmentSpirv)
        : pbrIblFragmentSpirv;
    const auto& iblNormalFragment = hasOcclusion
        ? (packedData ? occlusionNormalPackedFragmentSpirv : occlusionNormalFragmentSpirv)
        : pbrIblNormalMapFragmentSpirv;
    if (aoData && (normalMapTextureData ? iblNormalFragment : iblFragment).empty()) {
      ATLANTIS_LOG_ERROR("Missing occlusion shader");
      continue;
    }
    if (!ibl && packedData && (normalMapTextureData ? packedNormalFragmentSpirv : packedFragmentSpirv).empty()) {
      ATLANTIS_LOG_ERROR("Missing metallic-roughness shader");
      continue;
    }
#ifdef ATLANTIS_OPAQUE_PROBE
    const bool useOpaqueRecord = opaqueRecordShaders &&
        materialIt->second.kind == atlantis::asset_system::MaterialKind::PbrDirectLit &&
        materialIt->second.alphaMode != atlantis::asset_system::MaterialAlphaMode::Blend &&
        materialIt->second.alphaMode != atlantis::asset_system::MaterialAlphaMode::Additive;
    const unsigned recordVariant =
        (normalMapTextureData ? 1u : 0u) | (packedData ? 2u : 0u) | (hasOcclusion ? 4u : 0u);
#endif
    const atlantis::asset_system::TextureAssetData* macroTintData = nullptr;
    const atlantis::asset_system::TextureAssetData* layerAlbedoHeightData = nullptr;
    const atlantis::asset_system::TextureAssetData* layerNormalData = nullptr;
    const atlantis::asset_system::TextureAssetData* layerArmData = nullptr;
    const atlantis::asset_system::TextureAssetData* splatWeight1Data = nullptr;
    if (materialIt->second.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplat) {
      macroTintData = &textureDataMap.at(materialIt->second.macroTintMap);
      layerAlbedoHeightData = &textureDataMap.at(materialIt->second.layerAlbedoHeightAtlas);
      layerNormalData = &textureDataMap.at(materialIt->second.layerNormalAtlas);
      layerArmData = &textureDataMap.at(materialIt->second.layerArmAtlas);
    } else if (materialIt->second.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplatArray) {
      if (materialIt->second.splatWeightMap1 != 0) {
        splatWeight1Data = &textureDataMap.at(materialIt->second.splatWeightMap1);
      }
      macroTintData = &textureDataMap.at(materialIt->second.macroTintMap);
      layerAlbedoHeightData = &textureDataMap.at(materialIt->second.layerAlbedoHeightArray);
      layerNormalData = &textureDataMap.at(materialIt->second.layerNormalArray);
      layerArmData = &textureDataMap.at(materialIt->second.layerArmArray);
    }
    auto candidateResult = realizeOneMaterialCandidate(
        device, unlitTexturedVertexInputLayout, unlitTexturedVertexSpirv, unlitTexturedFragmentSpirv,
        litTexturedVertexInputLayout, litTexturedVertexSpirv, litTexturedFragmentSpirv, pbrDirectLitVertexInputLayout,
        pbrDirectLitVertexSpirv, packedData ? packedFragmentSpirv : pbrDirectLitFragmentSpirv,
        pbrIblVertexInputLayout, pbrIblVertexSpirv,
        iblFragment, pbrDirectLitNormalMapVertexInputLayout, pbrDirectLitNormalMapVertexSpirv,
        packedData ? packedNormalFragmentSpirv : pbrDirectLitNormalMapFragmentSpirv,
        pbrIblNormalMapVertexInputLayout, pbrIblNormalMapVertexSpirv,
        iblNormalFragment, pbrClearcoatIblVertexInputLayout, pbrClearcoatIblVertexSpirv,
        pbrClearcoatIblFragmentSpirv, pbrClearcoatIblNormalMapVertexInputLayout, pbrClearcoatIblNormalMapVertexSpirv,
        pbrClearcoatIblNormalMapFragmentSpirv, pbrSheenIblVertexInputLayout, pbrSheenIblVertexSpirv,
        pbrSheenIblFragmentSpirv, pbrSheenIblNormalMapVertexInputLayout, pbrSheenIblNormalMapVertexSpirv,
        pbrSheenIblNormalMapFragmentSpirv, pbrAnisotropicIblVertexInputLayout, pbrAnisotropicIblVertexSpirv,
        pbrAnisotropicIblFragmentSpirv, pbrAnisotropicIblNormalMapVertexInputLayout,
        pbrAnisotropicIblNormalMapVertexSpirv, pbrAnisotropicIblNormalMapFragmentSpirv,
        ibl, id,
        materialIt->second, textureIt->second, normalMapTextureData, emissiveTextureData, effectiveSampledTextures,
        defaultEmissiveTexture, packedData, aoData
#ifdef ATLANTIS_OPAQUE_PROBE
        , useOpaqueRecord ? &(*opaqueRecordShaders)[recordVariant] : nullptr
#endif
        , terrainSplatShaders, macroTintData, layerAlbedoHeightData, layerNormalData, layerArmData, splatWeight1Data
        );
    if (candidateResult.isErr()) {
      ATLANTIS_LOG_ERROR("realizeOneMaterialCandidate() failed -- material stays pending, retried next frame");
      continue;
    }

    RealizedMaterialCandidate candidate = std::move(candidateResult.value());
    if (candidate.newSampledTexture) {
      buildTextureUploadPass(uploadBuilder, **candidate.stagingBuffer, *candidate.newSampledTexture,
                             candidate.uploadRegions);
      effectiveSampledTextures.emplace(candidate.textureAssetId, candidate.newSampledTexture.get());
      uploadedTextures.push_back(candidate.newSampledTexture.get());
    }
    if (candidate.newNormalMapTexture) {
      buildTextureUploadPass(uploadBuilder, **candidate.normalMapStagingBuffer, *candidate.newNormalMapTexture,
                             candidate.normalMapUploadRegions);
      effectiveSampledTextures.emplace(candidate.normalMapTextureAssetId, candidate.newNormalMapTexture.get());
      uploadedTextures.push_back(candidate.newNormalMapTexture.get());
    }
    if (candidate.newEmissiveTexture) {
      buildTextureUploadPass(uploadBuilder, **candidate.emissiveStagingBuffer, *candidate.newEmissiveTexture,
                             candidate.emissiveUploadRegions);
      effectiveSampledTextures.emplace(candidate.emissiveTextureAssetId, candidate.newEmissiveTexture.get());
      uploadedTextures.push_back(candidate.newEmissiveTexture.get());
    }
    if (candidate.newPackedTexture) {
      buildTextureUploadPass(uploadBuilder, **candidate.packedStagingBuffer, *candidate.newPackedTexture,
                             candidate.packedUploadRegions);
      effectiveSampledTextures.emplace(candidate.packedTextureAssetId, candidate.newPackedTexture.get());
      uploadedTextures.push_back(candidate.newPackedTexture.get());
    }
    if (candidate.newOcclusionTexture) {
      buildTextureUploadPass(uploadBuilder, **candidate.occlusionStagingBuffer, *candidate.newOcclusionTexture,
                             candidate.occlusionUploadRegions);
      effectiveSampledTextures.emplace(candidate.occlusionTextureAssetId, candidate.newOcclusionTexture.get());
      uploadedTextures.push_back(candidate.newOcclusionTexture.get());
    }
    if (candidate.newMacroTintTexture) {
      buildTextureUploadPass(uploadBuilder, **candidate.macroTintStagingBuffer, *candidate.newMacroTintTexture,
                             candidate.macroTintUploadRegions);
      effectiveSampledTextures.emplace(candidate.macroTintTextureAssetId, candidate.newMacroTintTexture.get());
      uploadedTextures.push_back(candidate.newMacroTintTexture.get());
    }
    if (candidate.newLayerAlbedoHeightTexture) {
      buildTextureUploadPass(uploadBuilder, **candidate.layerAlbedoHeightStagingBuffer,
                             *candidate.newLayerAlbedoHeightTexture, candidate.layerAlbedoHeightUploadRegions);
      effectiveSampledTextures.emplace(candidate.layerAlbedoHeightTextureAssetId,
                                       candidate.newLayerAlbedoHeightTexture.get());
      uploadedTextures.push_back(candidate.newLayerAlbedoHeightTexture.get());
    }
    if (candidate.newLayerNormalTexture) {
      buildTextureUploadPass(uploadBuilder, **candidate.layerNormalStagingBuffer, *candidate.newLayerNormalTexture,
                             candidate.layerNormalUploadRegions);
      effectiveSampledTextures.emplace(candidate.layerNormalTextureAssetId, candidate.newLayerNormalTexture.get());
      uploadedTextures.push_back(candidate.newLayerNormalTexture.get());
    }
    if (candidate.newLayerArmTexture) {
      buildTextureUploadPass(uploadBuilder, **candidate.layerArmStagingBuffer, *candidate.newLayerArmTexture,
                             candidate.layerArmUploadRegions);
      effectiveSampledTextures.emplace(candidate.layerArmTextureAssetId, candidate.newLayerArmTexture.get());
      uploadedTextures.push_back(candidate.newLayerArmTexture.get());
    }
    if (candidate.newSplatWeight1Texture) {
      buildTextureUploadPass(uploadBuilder, **candidate.splatWeight1StagingBuffer, *candidate.newSplatWeight1Texture,
                             candidate.splatWeight1UploadRegions);
      effectiveSampledTextures.emplace(candidate.splatWeight1TextureAssetId, candidate.newSplatWeight1Texture.get());
      uploadedTextures.push_back(candidate.newSplatWeight1Texture.get());
    }
    realized.emplace(id, std::move(candidate));
  }

  if (!uploadedTextures.empty()) {
    auto compileResult = uploadBuilder.compile();
    ATLANTIS_CHECK_MSG(compileResult.isOk(), "realizePendingMaterials(): the upload-only RenderGraph never fails to "
                                              "compile (one TransferDestination write per pass, no cross-pass "
                                              "dependency)");
    std::vector<render_graph::ResourceBinding> bindings;
    bindings.reserve(uploadedTextures.size());
    for (std::size_t i = 0; i < uploadedTextures.size(); ++i) {
      bindings.push_back({.resource = compileResult.value().resourceAt(i),
                           .sampledTexture = uploadedTextures[i],
                           .finalState = atlantis::rhi::ResourceState::ShaderRead});
    }
    render_graph::execute(compileResult.value(), bindings, commandList);
  }

  return realized;
}

atlantis::Result<RealizedMaterialCandidate, MaterialRealizationError> recordLookLutUpload(
    rhi::Device& device, rhi::CommandList& commands, asset_system::AssetId id,
    const asset_system::TextureAssetData& data) {
  using Upload = Result<RealizedMaterialCandidate, MaterialRealizationError>;
  ATLANTIS_CHECK(data.layout == asset_system::TextureDataLayout::LookLutRgba16Float);
  RealizedMaterialCandidate candidate;
  candidate.textureAssetId = id;
  if (const auto error = createBaseColorUpload(device, data, candidate)) return Upload::Err(*error);

  render_graph::RenderGraphBuilder builder;
  buildTextureUploadPass(builder, **candidate.stagingBuffer, *candidate.newSampledTexture, candidate.uploadRegions);
  const auto graph = builder.compile();
  ATLANTIS_CHECK_MSG(graph.isOk(), "A one-pass look LUT upload graph always compiles");
  const render_graph::ResourceBinding binding{
      .resource = graph.value().resourceAt(0), .sampledTexture = candidate.newSampledTexture.get(),
      .finalState = rhi::ResourceState::ShaderRead};
  render_graph::execute(graph.value(), {binding}, commands);
  return Upload::Ok(std::move(candidate));
}

atlantis::Result<DefaultEmissiveTexture, MaterialRealizationError> createDefaultEmissiveTexture(
    atlantis::rhi::Device& device, atlantis::rhi::CommandList& commandList) {
  using ResultT = atlantis::Result<DefaultEmissiveTexture, MaterialRealizationError>;
  namespace render_graph = atlantis::render_graph;

  DefaultEmissiveTexture result;
  auto textureResult = device.createSampledTexture(SampledTextureCreateParams{
      .extent = Extent2D{1, 1},
      .format = SampledTextureFormat::Rgba8Unorm,
      .mipLevelCount = 1,
      .debugName = ATL_DEBUG_NAME("default_emissive_texture")});
  if (textureResult.isErr()) return ResultT::Err(MaterialRealizationError::SampledTextureCreateFailed);
  result.texture = std::move(textureResult.value());

  constexpr std::uint8_t kWhiteTexel[4] = {255, 255, 255, 255};
  auto stagingResult = device.createBuffer(
      {.purpose = BufferPurpose::Staging, .sizeBytes = sizeof(kWhiteTexel), .debugName = ATL_DEBUG_NAME("default_emissive_staging")});
  if (stagingResult.isErr()) return ResultT::Err(MaterialRealizationError::StagingBufferCreateFailed);
  std::memcpy(stagingResult.value()->mappedData(), kWhiteTexel, sizeof(kWhiteTexel));
  result.stagingBuffer = std::move(stagingResult.value());

  const std::vector<atlantis::rhi::SampledTextureUploadRegion> regions = {
      {.bufferOffsetBytes = 0, .mipLevel = 0, .extent = Extent2D{1, 1}}};
  render_graph::RenderGraphBuilder uploadBuilder;
  buildTextureUploadPass(uploadBuilder, *result.stagingBuffer, *result.texture, regions);
  auto compileResult = uploadBuilder.compile();
  ATLANTIS_CHECK_MSG(compileResult.isOk(), "createDefaultEmissiveTexture(): a one-pass upload graph always compiles");
  const std::vector<render_graph::ResourceBinding> bindings = {
      {.resource = compileResult.value().resourceAt(0),
       .sampledTexture = result.texture.get(),
       .finalState = atlantis::rhi::ResourceState::ShaderRead}};
  render_graph::execute(compileResult.value(), bindings, commandList);
  return ResultT::Ok(std::move(result));
}

atlantis::Result<RealizedMaterialCandidate, MaterialRealizationError> recordPreviewPbrMaterial(
    atlantis::rhi::Device& device, atlantis::rhi::CommandList& list, atlantis::rhi::PipelineCreateParams shader,
    atlantis::asset_system::AssetId materialId, const atlantis::asset_system::MaterialAssetData& material,
    const atlantis::asset_system::TextureAssetData& texture, const atlantis::rhi::SampledTexture* whiteEmissive,
    const atlantis::asset_system::TextureAssetData* normal, const atlantis::asset_system::TextureAssetData* emissive,
    const atlantis::asset_system::TextureAssetData* packed,
    const atlantis::asset_system::TextureAssetData* occlusion, bool studioIbl) {
  using E = MaterialRealizationError;
  using R = atlantis::Result<RealizedMaterialCandidate, E>;
  namespace rg = atlantis::render_graph;
  ATLANTIS_CHECK(material.kind == atlantis::asset_system::MaterialKind::PbrDirectLit &&
                 material.alphaMode == atlantis::asset_system::MaterialAlphaMode::Opaque);
  const auto sharedColor = material.emissiveTexture && material.emissiveTexture == material.textureAsset;
  ATLANTIS_CHECK((normal != nullptr) == (material.normalMapTexture != 0));
  ATLANTIS_CHECK((packed != nullptr) == (material.metallicRoughnessMap != 0));
  ATLANTIS_CHECK(emissive || sharedColor || whiteEmissive);
  RealizedMaterialCandidate candidate;
  candidate.materialAssetId = materialId;
  candidate.textureAssetId = material.textureAsset;
  if (const auto error = createBaseColorUpload(device, texture, candidate)) return R::Err(*error);

  if (normal) {
    RealizedMaterialCandidate upload;
    upload.textureAssetId = material.normalMapTexture;
    if (const auto error = createBaseColorUpload(device, *normal, upload)) return R::Err(*error);
    candidate.newNormalMapTexture = std::move(upload.newSampledTexture);
    candidate.normalMapStagingBuffer = std::move(upload.stagingBuffer);
    candidate.normalMapUploadRegions = std::move(upload.uploadRegions);
  }
  if (emissive) {
    RealizedMaterialCandidate upload;
    upload.textureAssetId = material.emissiveTexture;
    if (const auto error = createBaseColorUpload(device, *emissive, upload)) return R::Err(*error);
    candidate.newEmissiveTexture = std::move(upload.newSampledTexture);
    candidate.emissiveStagingBuffer = std::move(upload.stagingBuffer);
    candidate.emissiveUploadRegions = std::move(upload.uploadRegions);
  }
  ATLANTIS_CHECK((occlusion != nullptr) == (material.occlusionMap != 0));
  ATLANTIS_CHECK(!occlusion || studioIbl);
  const auto uploadMap = [&](const auto* map, auto id, auto& texture, auto& staging, auto& regions)
      -> std::optional<MaterialRealizationError> {
    if (!map) return {};
    RealizedMaterialCandidate upload;
    upload.textureAssetId = id;
    if (const auto error = createBaseColorUpload(device, *map, upload)) return error;
    texture = std::move(upload.newSampledTexture);
    staging = std::move(upload.stagingBuffer);
    regions = std::move(upload.uploadRegions);
    return {};
  };
  if (const auto error = uploadMap(packed, material.metallicRoughnessMap, candidate.newPackedTexture,
                                  candidate.packedStagingBuffer, candidate.packedUploadRegions))
    return R::Err(*error);
  if (const auto error = uploadMap(occlusion, material.occlusionMap, candidate.newOcclusionTexture,
                                  candidate.occlusionStagingBuffer, candidate.occlusionUploadRegions))
    return R::Err(*error);
  const auto deepest = std::max({texture.mipCount, normal ? normal->mipCount : 1u,
                                emissive ? emissive->mipCount : 1u});
  auto sampler = createMaterialSampler(device, material, candidate, deepest - 1);
  if (sampler.isErr()) return R::Err(E::SamplerCreateFailed);
  candidate.sampler = std::move(sampler.value());

  shader.colorFormat = atlantis::rhi::HdrFormat::Rgba16Float;
  shader.depthFormat = DepthFormat::D32Sfloat;
  shader.pushConstantSizeBytes = pushConstantSizeBytesFor(material.kind);
  shader.sampledTextureBindingCount =
      sampledTextureBindingCountFor(material.kind, studioIbl, normal != nullptr) + (packed ? 1u : 0u) + (occlusion ? 1u : 0u);
  const auto* emission = emissive ? candidate.newEmissiveTexture.get() :
      sharedColor ? candidate.newSampledTexture.get() : whiteEmissive;
  auto made = createMaterial(
      device, shader, candidate.newSampledTexture.get(), candidate.sampler.get(), pushConstantLayoutFor(material.kind),
      {material.baseColorFactor[0], material.baseColorFactor[1], material.baseColorFactor[2], material.baseColorFactor[3]},
      material.metallicFactor, material.roughnessFactor, studioIbl ? atlantis::renderer::MaterialEnvironmentBinding::Ibl
                                         : atlantis::renderer::MaterialEnvironmentBinding::None,
      candidate.newNormalMapTexture.get(), 0.0f, 0.0f, {}, 0.0f, 0.0f, 0.0f,
      {material.emissiveFactor[0], material.emissiveFactor[1], material.emissiveFactor[2]},
      atlantis::renderer::MaterialAlphaMode::Opaque, 0.0f, emission,
      packed ? candidate.newPackedTexture.get() : nullptr,
      candidate.newOcclusionTexture.get());
  if (made.isErr()) return R::Err(E::MaterialCreateFailed);
  candidate.material = std::make_unique<atlantis::renderer::Material>(std::move(made.value()));

  rg::RenderGraphBuilder upload;
  std::vector<atlantis::rhi::SampledTexture*> textures;
  const auto record = [&](const auto& resource, const auto& staging, const auto& regions) {
    if (!resource) return;
    buildTextureUploadPass(upload, **staging, *resource, regions);
    textures.push_back(resource.get());
  };
  record(candidate.newSampledTexture, candidate.stagingBuffer, candidate.uploadRegions);
  record(candidate.newNormalMapTexture, candidate.normalMapStagingBuffer, candidate.normalMapUploadRegions);
  record(candidate.newEmissiveTexture, candidate.emissiveStagingBuffer, candidate.emissiveUploadRegions);
  record(candidate.newPackedTexture, candidate.packedStagingBuffer, candidate.packedUploadRegions);
  record(candidate.newOcclusionTexture, candidate.occlusionStagingBuffer, candidate.occlusionUploadRegions);
  const auto compiled = upload.compile();
  ATLANTIS_CHECK_MSG(compiled.isOk(), "Independent preview uploads form a valid graph");
  std::vector<rg::ResourceBinding> bindings;
  for (std::size_t i = 0; i < textures.size(); ++i) {
    bindings.push_back({.resource = compiled.value().resourceAt(i), .sampledTexture = textures[i],
                        .finalState = atlantis::rhi::ResourceState::ShaderRead});
  }
  rg::execute(compiled.value(), bindings, list);
  return R::Ok(std::move(candidate));
}

bool isSrgbFormat(atlantis::rhi::Format format) {
  switch (format) {
    case atlantis::rhi::Format::Unknown:
    case atlantis::rhi::Format::Bgra8Unorm:
    case atlantis::rhi::Format::Rgba8Unorm:
      return false;
    case atlantis::rhi::Format::Bgra8Srgb:
    case atlantis::rhi::Format::Rgba8Srgb:
      return true;
  }
  ATLANTIS_CHECK_MSG(false, "isSrgbFormat(): unreachable -- Format's own closed switch above is exhaustive");
  return false;  // never reached
}

AlphaModeRealization alphaModeRealizationFor(atlantis::asset_system::MaterialAlphaMode alphaMode) {
  switch (alphaMode) {
    case atlantis::asset_system::MaterialAlphaMode::Opaque:
      return {.colorBlendMode = atlantis::rhi::ColorBlendMode::Disabled,
              .depthWriteEnabled = true,
              .rendererAlphaMode = atlantis::renderer::MaterialAlphaMode::Opaque};
    case atlantis::asset_system::MaterialAlphaMode::Mask:
      return {.colorBlendMode = atlantis::rhi::ColorBlendMode::Disabled,
              .depthWriteEnabled = true,
              .rendererAlphaMode = atlantis::renderer::MaterialAlphaMode::Mask};
    case atlantis::asset_system::MaterialAlphaMode::Blend:
      return {.colorBlendMode = atlantis::rhi::ColorBlendMode::PremultipliedAlpha,
              .depthWriteEnabled = false,
              .cullMode = atlantis::rhi::CullMode::Back,
              .premultiplyDiffuseAlpha = true,
              .rendererAlphaMode = atlantis::renderer::MaterialAlphaMode::Blend};
    case atlantis::asset_system::MaterialAlphaMode::Additive:
      // Spec 0261 R2 / ADR 0298 D1: double-sided commutative HDR addition;
      // shader outputs straight RGB+alpha so hardware evaluates src.rgb * src.a + dst.rgb.
      return {.colorBlendMode = atlantis::rhi::ColorBlendMode::Additive,
              .depthWriteEnabled = false,
              .cullMode = atlantis::rhi::CullMode::None,
              .premultiplyDiffuseAlpha = false,
              .rendererAlphaMode = atlantis::renderer::MaterialAlphaMode::Additive};
  }
  ATLANTIS_CHECK_MSG(false, "alphaModeRealizationFor(): unreachable -- MaterialAlphaMode's closed switch is exhaustive");
  return {};
}

std::uint32_t sampledTextureBindingCountFor(atlantis::asset_system::MaterialKind kind, bool environmentEnabled,
                                             bool hasNormalMap) {
  switch (kind) {
    case atlantis::asset_system::MaterialKind::UnlitTextured:
    case atlantis::asset_system::MaterialKind::LitTextured:
      return 1U;
    // Plan 0046 Milestone 1 (ADR-0096): every PBR count below is one more
    // than before -- the emissive texture at the last binding.
    case atlantis::asset_system::MaterialKind::PbrDirectLit:
      if (hasNormalMap) return environmentEnabled ? 6U : 4U;
      return environmentEnabled ? 5U : 3U;
    // Plan 0035 Milestone 2 (ADR-0081): PbrClearcoat's own binding
    // layout has no shadow-map slot (this Milestone's own disclosed
    // IBL-only, no-shadow scope) -- base-color@1, environment
    // cubemap@2, DFG LUT@3 (+normal map@4 when hasNormalMap) --
    // pbr_clearcoat_ibl.slang/pbr_clearcoat_ibl_normal_map.slang both
    // declare exactly that many bindings. environmentEnabled is
    // asserted true elsewhere (selectShaderPair()) for this kind; the
    // false arms here exist only so this function itself stays a total
    // function over its own parameter domain, never called in that
    // configuration in practice.
    case atlantis::asset_system::MaterialKind::PbrClearcoat:
      if (hasNormalMap) return environmentEnabled ? 5U : 4U;
      return environmentEnabled ? 4U : 3U;
    // Plan 0035 Milestone 3 (ADR-0081): PbrSheen's own binding layout is
    // identical in shape to PbrClearcoat's own immediately above --
    // pbr_sheen_ibl.slang/pbr_sheen_ibl_normal_map.slang declare the
    // same base-color@1/environment@2/DFG-LUT@3(/normal-map@4) bindings.
    case atlantis::asset_system::MaterialKind::PbrSheen:
      if (hasNormalMap) return environmentEnabled ? 5U : 4U;
      return environmentEnabled ? 4U : 3U;
    // Plan 0035 Milestone 4 (ADR-0081): PbrAnisotropic's own binding
    // layout is identical in shape to PbrClearcoat/PbrSheen's own
    // immediately above -- pbr_anisotropic_ibl.slang/
    // pbr_anisotropic_ibl_normal_map.slang declare the same base-
    // color@1/environment@2/DFG-LUT@3(/normal-map@4) bindings. The
    // extra tangent vertex attribute both variants need is orthogonal
    // to this descriptor-binding count -- no new binding for it.
    case atlantis::asset_system::MaterialKind::PbrAnisotropic:
      if (hasNormalMap) return environmentEnabled ? 5U : 4U;
      return environmentEnabled ? 4U : 3U;
    case atlantis::asset_system::MaterialKind::PbrTerrainSplat:
      return environmentEnabled ? 8U : 6U;
    case atlantis::asset_system::MaterialKind::PbrTerrainSplatArray:
      return environmentEnabled ? 9U : 7U;
  }
  ATLANTIS_CHECK_MSG(
      false, "sampledTextureBindingCountFor(): unreachable -- MaterialKind's own closed switch above is exhaustive");
  return 1U;  // never reached
}

// Plan 0024 Milestone 6 (correction, ADR-0068 D-4): rebuildMaterialsForFormatChange()
// and FormatRebuildCandidates are retired here -- see material_realization.h's
// own comment at this exact point for the full reasoning. Every
// geometry Pipeline now targets the fixed HdrFormat::Rgba16Float
// unconditionally (realizeOneMaterialCandidate() above,
// runtime_application.cpp's own fallbackMaterial_ startup creation),
// so no format-triggered Material rebuild exists anywhere in this
// module any longer.

}  // namespace atlantis::runtime
