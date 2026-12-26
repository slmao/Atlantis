#include "catalog_test_support.h"

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/cook.h>
#include <atlantis/asset_system/cook_material.h>
#include <atlantis/asset_system/cook_scene.h>
#include <atlantis/asset_system/cook_texture.h>
#include <atlantis/asset_system/material_artifact.h>
#include <atlantis/asset_system/material_source.h>
#include <atlantis/asset_system/material_types.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/texture_types.h>
#include <atlantis/render_graph/execution.h>
#include <atlantis/renderer/material.h>
#include <atlantis/rhi/device.h>
#include <atlantis/rhi/offscreen_target.h>
#include <atlantis/rhi/pipeline.h>
#include <atlantis/rhi/types.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/runtime/init_error.h>
#include <atlantis/runtime/material_realization.h>
#include <atlantis/runtime/runtime_application.h>
#include <atlantis/runtime/scene_load.h>
#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/shader_system/reflection_loader.h>
#include <atlantis/shader_system/rhi_integration/vertex_input_mapping.h>
#include <atlantis/vulkan_backend/vulkan_backend.h>

#include "../../src/vulkan_backend/src/vulkan_descriptor_pool_growth.h"

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <memory>
#include <numeric>
#include <optional>
#include <random>
#include <string>
#include <unordered_map>
#include <vector>

#include <catch2/catch_test_macros.hpp>

#include <atlantis/asset_system/asset_guid.h>
#include <string_view>

namespace {

// Plan 0047 M3: a deterministic, non-nil test identity per logical path, so
// a test's cross-references (scene -> mesh, material -> texture) agree.
[[nodiscard]] atlantis::asset_system::AssetGuid testAssetGuid(std::string_view key) {
  return atlantis::asset_system::deriveAssetGuid(
      atlantis::asset_system::parseAssetGuid("00470047-0047-4047-8047-004700470047").value(), key);
}

// Plan 0047 P9: the guid= a generated node line carries -- the same
// derivation the literal node lines use, keyed by node_id.
[[nodiscard]] std::string testNodeGuidToken(std::uint32_t nodeId) {
  return " guid=" + atlantis::asset_system::toString(atlantis::asset_system::deriveEntityGuid(
                        atlantis::asset_system::parseAssetGuid("00470047-0047-4047-8047-004700470047").value(),
                        "node/" + std::to_string(nodeId)));
}

}  // namespace
// Regression coverage for a real, previously-undisclosed gap found during
// this PR's own final centralized review: RuntimeApplication::runFrame()'s
// wait-then-publish gate (Spec 0018 D8 step 5 / Plan 0018 Section P12) must
// trigger on "at least one material was newly realized this frame", not
// narrowed to "at least one NEW TEXTURE was newly uploaded this frame". A
// material whose own texture is already realized (D10 dedup against a
// texture a DIFFERENT material realized in an EARLIER frame -- as opposed
// to the same-frame dedup Milestone 12's own existing coverage already
// proves) still returns a non-null Sampler/Material from
// realizePendingMaterials() with a null newSampledTexture -- exercised here
// directly against the real, Runtime-shared computePendingMaterialIds()/
// realizePendingMaterials() (material_realization.h), the same functions
// runFrame() itself calls, never duplicated.
//
// GPU-required (real Device, real Sampler/SampledTexture/Pipeline
// creation), zero window (OffscreenTarget, matching every other headless
// GPU test's established pattern) -- tagged "gpu".

namespace {

using atlantis::asset_system::AssetId;
using atlantis::asset_system::MaterialAssetData;
using atlantis::asset_system::MaterialKind;
using atlantis::asset_system::TextureAssetData;
using atlantis::asset_system::TextureColorSpace;
using atlantis::rhi::Extent2D;
using atlantis::rhi::Format;
using atlantis::rhi::VertexInputLayout;
using atlantis::runtime::computePendingMaterialIds;
using atlantis::runtime::realizePendingMaterials;
using atlantis::runtime::RealizedMaterialCandidate;
using atlantis::shader_system::loadReflectionMetadata;
using atlantis::shader_system::ReflectionMetadata;
using atlantis::shader_system::rhi_integration::MeshVertexAttributeSchema;
using atlantis::shader_system::rhi_integration::toVertexInputLayout;

// Duplicated, not shared -- matches every other composition root's own
// established "duplicated Vertex schema + loadSpirvFile()" precedent
// (runtime_application.cpp, material_demo_fixture.cpp). Plan 0019
// Section P6: normal appended (matching the real mesh v3 44-byte
// stride) so litTexturedVertexLayout() below has a real offset to name
// -- this file never actually uploads real vertex data through these
// layouts (it tests Material/Pipeline construction, not drawing).
struct Vertex {
  float position[3];
  float color[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};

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

[[nodiscard]] std::optional<VertexInputLayout> unlitTexturedVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
      MeshVertexAttributeSchema{.location = 1, .offsetBytes = offsetof(Vertex, uv)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0019 Section P6: realizePendingMaterials()'s own widened
// signature requires a real litTextured* trio at every call site, even
// here, where no test in this file ever realizes a
// MaterialKind::LitTextured material.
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

// Plan 0023 Milestone 5: realizePendingMaterials()'s own further-
// widened signature requires a real pbrDirectLit* trio at every call
// site, even here, where no test in this file ever realizes a
// MaterialKind::PbrDirectLit material. Byte-identical schema to
// litTexturedVertexLayout() above (pbr_direct_lit.slang's own vertex
// input matches lit_textured.slang's exactly, Milestone 4).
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

// Plan 0029 Section P15: realizeOneMaterialCandidate()'s own further-
// widened signature requires a real pbrDirectLitNormalMap* trio, needed
// by this file's own new normal-map upload-ordering TEST_CASE below --
// pbrDirectLitVertexLayout()'s own schema above plus a trailing
// tangent@3, matching pbr_direct_lit_normal_map.slang's own VertexInput
// exactly (Milestone 3).
[[nodiscard]] std::optional<VertexInputLayout> pbrDirectLitNormalMapVertexLayout(
    const ReflectionMetadata& vertexMetadata) {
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

[[nodiscard]] TextureAssetData makeSolidTextureData(std::uint32_t extent, std::uint8_t value) {
  TextureAssetData data;
  data.width = extent;
  data.height = extent;
  data.colorSpace = TextureColorSpace::Unorm;
  data.pixelBytes.assign(static_cast<std::size_t>(extent) * extent * 4, value);
  return data;
}

// minimal_mesh.slang own fallback-material vertex schema (position@0,
// color@1) -- matches runtime_application.cpp's own minimalMeshVertexLayout()
// exactly.
[[nodiscard]] std::optional<VertexInputLayout> fallbackVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = offsetof(Vertex, position)},
      MeshVertexAttributeSchema{.location = 1, .offsetBytes = offsetof(Vertex, color)},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(Vertex));
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0027 Milestone 7 (ADR-0072 D-3): shadow_cast.slang's own real,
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

[[nodiscard]] std::optional<VertexInputLayout> outputTransformVertexLayout(const ReflectionMetadata& vertexMetadata) {
  const std::vector<MeshVertexAttributeSchema> schema = {
      MeshVertexAttributeSchema{.location = 0, .offsetBytes = 0},
  };
  auto result = toVertexInputLayout(vertexMetadata, schema, sizeof(float) * 2);
  if (result.isErr()) return std::nullopt;
  return result.value();
}

// Plan 0046 Milestone 1 (ADR-0096): a stand-in for the Runtime's default
// emissive texture -- nothing in this file draws, so it is never sampled
// and needs no upload.
[[nodiscard]] std::unique_ptr<atlantis::rhi::SampledTexture> makeDefaultEmissiveStandIn(atlantis::rhi::Device& device) {
  auto result = device.createSampledTexture(atlantis::rhi::SampledTextureCreateParams{
      .extent = atlantis::rhi::Extent2D{1, 1}, .format = atlantis::rhi::SampledTextureFormat::Rgba8Unorm,
      .mipLevelCount = 1});
  REQUIRE(result.isOk());
  return std::move(result.value());
}

}  // namespace

TEST_CASE("A second material that dedups its texture against an EARLIER frame's already-realized texture is still "
          "reported realized, published, and never rebuilt on a later frame",
          "[runtime][gpu][material_realization]") {
  auto deviceResult =
      atlantis::vulkan_backend::createDevice({.applicationName = "Atlantis Material Realization GPU Tests",
                                               .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());
  const std::unique_ptr<atlantis::rhi::SampledTexture> defaultEmissive = makeDefaultEmissiveStandIn(*device);

  auto vertexSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.vert.spv");
  auto fragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.frag.spv");
  REQUIRE(vertexSpirv.has_value());
  REQUIRE(fragmentSpirv.has_value());
  auto vertexReflectionResult = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) +
                                                        "/textured_quad.vert.refl.json");
  REQUIRE(vertexReflectionResult.isOk());
  const auto vertexInputLayout = unlitTexturedVertexLayout(vertexReflectionResult.value());
  REQUIRE(vertexInputLayout.has_value());

  auto litVertexSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.vert.spv");
  auto litFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR) + "/lit_textured.frag.spv");
  REQUIRE(litVertexSpirv.has_value());
  REQUIRE(litFragmentSpirv.has_value());
  auto litVertexReflectionResult = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_LIT_TEXTURED_SHADER_DIR) +
                                                           "/lit_textured.vert.refl.json");
  REQUIRE(litVertexReflectionResult.isOk());
  const auto litLayout = litTexturedVertexLayout(litVertexReflectionResult.value());
  REQUIRE(litLayout.has_value());

  // Plan 0023 Milestone 5: the fourth, MaterialKind::PbrDirectLit
  // built-in shader pair -- material_realization.h's own further-widened
  // realizePendingMaterials() call needs a real pbrDirectLit* trio too,
  // even where this TEST_CASE never realizes one.
  auto pbrVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.vert.spv");
  auto pbrFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.frag.spv");
  REQUIRE(pbrVertexSpirv.has_value());
  REQUIRE(pbrFragmentSpirv.has_value());
  auto pbrVertexReflectionResult = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) +
                                                           "/pbr_direct_lit.vert.refl.json");
  REQUIRE(pbrVertexReflectionResult.isOk());
  const auto pbrLayout = pbrDirectLitVertexLayout(pbrVertexReflectionResult.value());
  REQUIRE(pbrLayout.has_value());

  constexpr Extent2D kExtent{4, 4};
  auto offscreenResult = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreenResult.isOk());
  std::unique_ptr<atlantis::rhi::OffscreenTarget> offscreenTarget = std::move(offscreenResult.value());

  constexpr AssetId kTextureId = 100;
  constexpr AssetId kMaterialA = 1;
  constexpr AssetId kMaterialB = 2;

  std::unordered_map<AssetId, MaterialAssetData> materialDataMap;
  materialDataMap.emplace(kMaterialA, MaterialAssetData{.kind = MaterialKind::UnlitTextured,
                                                         .textureAsset = kTextureId});
  materialDataMap.emplace(kMaterialB, MaterialAssetData{.kind = MaterialKind::UnlitTextured,
                                                         .textureAsset = kTextureId});
  std::unordered_map<AssetId, TextureAssetData> textureDataMap;
  textureDataMap.emplace(kTextureId, makeSolidTextureData(4, 0x7F));

  std::unordered_map<AssetId, std::unique_ptr<atlantis::rhi::SampledTexture>> sampledTextureResourceMap;
  std::unordered_map<AssetId, std::unique_ptr<atlantis::rhi::Sampler>> samplerResourceMap;
  std::unordered_map<AssetId, std::unique_ptr<atlantis::renderer::Material>> materialResourceMap;

  // ---- "Frame" 1: only kMaterialA is referenced/pending. ----
  {
    auto acquireResult = offscreenTarget->acquireTarget();
    REQUIRE(acquireResult.isOk());
    std::unique_ptr<atlantis::rhi::RenderTarget> target = std::move(acquireResult.value());

    const std::vector<AssetId> pendingIds =
        computePendingMaterialIds({kMaterialA}, /*alreadyRealizedIds=*/{});
    REQUIRE(pendingIds == std::vector<AssetId>{kMaterialA});

    auto commandListResult = device->createCommandList();
    REQUIRE(commandListResult.isOk());
    std::unique_ptr<atlantis::rhi::CommandList> commandList = std::move(commandListResult.value());

    std::unordered_map<AssetId, RealizedMaterialCandidate> realized =
        realizePendingMaterials(*device, *commandList, *vertexInputLayout, *vertexSpirv, *fragmentSpirv,
                                 *litLayout, *litVertexSpirv, *litFragmentSpirv, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv, pendingIds,
                                 sampledTextureResourceMap, materialDataMap, textureDataMap, *defaultEmissive);
    REQUIRE(realized.size() == 1);
    REQUIRE(realized.at(kMaterialA).newSampledTexture != nullptr);
    REQUIRE(realized.at(kMaterialA).sampler != nullptr);
    REQUIRE(realized.at(kMaterialA).material != nullptr);

    auto submitResult = device->submit(std::move(commandList), *target);
    REQUIRE(submitResult.isOk());
    REQUIRE(device->waitIdle().isOk());  // real texture upload this frame -- staging buffer lifetime, D8 step 5.

    for (auto& [assetId, candidate] : realized) {
      sampledTextureResourceMap.emplace(candidate.textureAssetId, std::move(candidate.newSampledTexture));
      samplerResourceMap.emplace(assetId, std::move(candidate.sampler));
      materialResourceMap.emplace(assetId, std::move(candidate.material));
    }
  }
  REQUIRE(sampledTextureResourceMap.size() == 1);
  REQUIRE(materialResourceMap.size() == 1);
  const atlantis::renderer::Material* materialAAddress = materialResourceMap.at(kMaterialA).get();

  // ---- "Frame" 2: kMaterialB newly referenced -- its own texture (kTextureId)
  // was already realized in Frame 1, by a DIFFERENT material. This is the
  // exact scenario runFrame()'s own former anyNewUploadThisFrame gate got
  // wrong (gated on "any candidate uploaded a texture", true only when a
  // NEW texture is involved) instead of the Plan/Spec-mandated "any
  // candidate was realized at all". ----
  {
    std::vector<AssetId> alreadyRealized;
    for (const auto& [id, material] : materialResourceMap) alreadyRealized.push_back(id);
    const std::vector<AssetId> pendingIds = computePendingMaterialIds({kMaterialA, kMaterialB}, alreadyRealized);
    REQUIRE(pendingIds == std::vector<AssetId>{kMaterialB});

    auto commandListResult = device->createCommandList();
    REQUIRE(commandListResult.isOk());
    std::unique_ptr<atlantis::rhi::CommandList> commandList = std::move(commandListResult.value());

    std::unordered_map<AssetId, RealizedMaterialCandidate> realized =
        realizePendingMaterials(*device, *commandList, *vertexInputLayout, *vertexSpirv, *fragmentSpirv,
                                 *litLayout, *litVertexSpirv, *litFragmentSpirv, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv, pendingIds,
                                 sampledTextureResourceMap, materialDataMap, textureDataMap, *defaultEmissive);

    // The exact invariant the fix restores: a cross-frame dedup candidate
    // still comes back non-empty, with a real Sampler/Material, even though
    // no NEW texture upload was needed.
    REQUIRE(realized.size() == 1);
    REQUIRE(realized.at(kMaterialB).newSampledTexture == nullptr);
    REQUIRE(realized.at(kMaterialB).sampler != nullptr);
    REQUIRE(realized.at(kMaterialB).material != nullptr);
    const bool anyMaterialRealizedThisFrame = !realized.empty();
    const bool anyNewUploadThisFrame = [&] {
      for (const auto& [id, candidate] : realized) {
        if (candidate.newSampledTexture) return true;
      }
      return false;
    }();
    REQUIRE(anyMaterialRealizedThisFrame);       // the correct, Plan/Spec-mandated gate
    REQUIRE_FALSE(anyNewUploadThisFrame);        // the bug's own former (wrong) gate -- must not be relied on

    auto acquireResult = offscreenTarget->acquireTarget();
    REQUIRE(acquireResult.isOk());
    std::unique_ptr<atlantis::rhi::RenderTarget> target = std::move(acquireResult.value());
    auto submitResult = device->submit(std::move(commandList), *target);
    REQUIRE(submitResult.isOk());
    // Gated on anyMaterialRealizedThisFrame, matching the fixed runFrame().
    REQUIRE(device->waitIdle().isOk());

    for (auto& [assetId, candidate] : realized) {
      if (candidate.newSampledTexture) {
        sampledTextureResourceMap.emplace(candidate.textureAssetId, std::move(candidate.newSampledTexture));
      }
      samplerResourceMap.emplace(assetId, std::move(candidate.sampler));
      materialResourceMap.emplace(assetId, std::move(candidate.material));
    }
  }
  // kMaterialB is now cached; kTextureId still shared (dedup, D10), never
  // re-uploaded; kMaterialA's own already-published Material was never
  // touched (address-stable across this whole sequence).
  REQUIRE(sampledTextureResourceMap.size() == 1);
  REQUIRE(samplerResourceMap.size() == 2);
  REQUIRE(materialResourceMap.size() == 2);
  REQUIRE(materialResourceMap.at(kMaterialA).get() == materialAAddress);

  // ---- "Frame" 3: both materials already realized -- nothing pending,
  // nothing rebuilt (proves kMaterialB was genuinely cached by Frame 2,
  // not silently dropped and re-created every frame). ----
  {
    std::vector<AssetId> alreadyRealized;
    for (const auto& [id, material] : materialResourceMap) alreadyRealized.push_back(id);
    const std::vector<AssetId> pendingIds = computePendingMaterialIds({kMaterialA, kMaterialB}, alreadyRealized);
    REQUIRE(pendingIds.empty());
  }

  materialResourceMap.clear();
  samplerResourceMap.clear();
  sampledTextureResourceMap.clear();
  REQUIRE(device->waitIdle().isOk());
}

// ---------------------------------------------------------------------
// Plan 0029 Section P15 (ADR-0074): a PbrDirectLit material with a
// normal map uploads BOTH its base-color and normal-map textures in the
// SAME frame (RealizedMaterialCandidate's own newSampledTexture and
// newNormalMapTexture both non-null after one realizeOneMaterialCandidate()
// call), and a second material sharing both the same base-color AND the
// same normal-map AssetId dedups against both -- neither is re-uploaded,
// mirroring the cross-frame base-color dedup coverage above, extended to
// the normal-map texture (which shares the SAME sampledTextureResourceMap_
// the base-color texture already uses, no new map).
TEST_CASE("A PbrDirectLit material with a normal map uploads base color and normal map in the same frame, and a "
          "second material sharing both textures dedups against both",
          "[runtime][gpu][material_realization][normal_map]") {
  auto deviceResult =
      atlantis::vulkan_backend::createDevice({.applicationName = "Atlantis Material Realization Normal-Map GPU Tests",
                                               .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());
  const std::unique_ptr<atlantis::rhi::SampledTexture> defaultEmissive = makeDefaultEmissiveStandIn(*device);

  auto pbrVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.vert.spv");
  auto pbrFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) + "/pbr_direct_lit.frag.spv");
  REQUIRE(pbrVertexSpirv.has_value());
  REQUIRE(pbrFragmentSpirv.has_value());
  auto pbrVertexReflectionResult = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_SHADER_DIR) +
                                                           "/pbr_direct_lit.vert.refl.json");
  REQUIRE(pbrVertexReflectionResult.isOk());
  const auto pbrLayout = pbrDirectLitVertexLayout(pbrVertexReflectionResult.value());
  REQUIRE(pbrLayout.has_value());

  auto pbrNormalMapVertexSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_NORMAL_MAP_SHADER_DIR) +
                                                "/pbr_direct_lit_normal_map.vert.spv");
  auto pbrNormalMapFragmentSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_NORMAL_MAP_SHADER_DIR) +
                                                  "/pbr_direct_lit_normal_map.frag.spv");
  REQUIRE(pbrNormalMapVertexSpirv.has_value());
  REQUIRE(pbrNormalMapFragmentSpirv.has_value());
  auto pbrNormalMapVertexReflectionResult =
      loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_PBR_DIRECT_LIT_NORMAL_MAP_SHADER_DIR) +
                              "/pbr_direct_lit_normal_map.vert.refl.json");
  REQUIRE(pbrNormalMapVertexReflectionResult.isOk());
  const auto pbrNormalMapLayout = pbrDirectLitNormalMapVertexLayout(pbrNormalMapVertexReflectionResult.value());
  REQUIRE(pbrNormalMapLayout.has_value());

  constexpr Extent2D kExtent{4, 4};
  auto offscreenResult = device->createOffscreenTarget({.extent = kExtent, .format = Format::Rgba8Unorm});
  REQUIRE(offscreenResult.isOk());
  std::unique_ptr<atlantis::rhi::OffscreenTarget> offscreenTarget = std::move(offscreenResult.value());

  constexpr AssetId kBaseColorTextureId = 200;
  constexpr AssetId kNormalMapTextureId = 201;
  constexpr AssetId kMaterialA = 10;
  constexpr AssetId kMaterialB = 11;

  std::unordered_map<AssetId, MaterialAssetData> materialDataMap;
  materialDataMap.emplace(kMaterialA, MaterialAssetData{.kind = MaterialKind::PbrDirectLit,
                                                         .textureAsset = kBaseColorTextureId,
                                                         .normalMapTexture = kNormalMapTextureId});
  materialDataMap.emplace(kMaterialB, MaterialAssetData{.kind = MaterialKind::PbrDirectLit,
                                                         .textureAsset = kBaseColorTextureId,
                                                         .normalMapTexture = kNormalMapTextureId});
  std::unordered_map<AssetId, TextureAssetData> textureDataMap;
  textureDataMap.emplace(kBaseColorTextureId, makeSolidTextureData(4, 0x7F));
  textureDataMap.emplace(kNormalMapTextureId, makeSolidTextureData(4, 0x80));

  // Same map the base-color texture already publishes into -- Plan 0029
  // Section P15's own "no new map" requirement.
  std::unordered_map<AssetId, std::unique_ptr<atlantis::rhi::SampledTexture>> sampledTextureResourceMap;
  std::unordered_map<AssetId, std::unique_ptr<atlantis::rhi::Sampler>> samplerResourceMap;
  std::unordered_map<AssetId, std::unique_ptr<atlantis::renderer::Material>> materialResourceMap;

  // ---- "Frame" 1: kMaterialA realizes both its base-color and its
  // normal-map texture in this ONE frame. ----
  {
    const std::vector<AssetId> pendingIds = computePendingMaterialIds({kMaterialA}, /*alreadyRealizedIds=*/{});
    REQUIRE(pendingIds == std::vector<AssetId>{kMaterialA});

    auto commandListResult = device->createCommandList();
    REQUIRE(commandListResult.isOk());
    std::unique_ptr<atlantis::rhi::CommandList> commandList = std::move(commandListResult.value());

    // pbrIbl*/pbrIblNormalMap* trios are dead-path filler here (this test
    // never sets environmentEnabled=true) -- reusing the real pbrDirectLit*/
    // pbrDirectLitNormalMap* trios above, mirroring every other no-
    // environment composition root's identical reuse pattern. Plan 0035
    // Milestone 2 (ADR-0081): the two new clearcoat trios are dead-path
    // filler for the identical reason.
    std::unordered_map<AssetId, RealizedMaterialCandidate> realized = realizePendingMaterials(
        *device, *commandList, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv,
        *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv,
        *pbrFragmentSpirv, *pbrNormalMapLayout, *pbrNormalMapVertexSpirv, *pbrNormalMapFragmentSpirv,
        *pbrNormalMapLayout, *pbrNormalMapVertexSpirv, *pbrNormalMapFragmentSpirv, *pbrLayout, *pbrVertexSpirv,
        *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv,
        // Plan 0035 Milestone 3 (ADR-0081): the two new sheen trios are
        // dead-path filler for the identical reason.
        *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv,
        // Plan 0035 Milestone 4 (ADR-0081): the two new anisotropic trios
        // are dead-path filler for the identical reason.
        *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv,
        /*environmentEnabled=*/false, pendingIds, sampledTextureResourceMap, materialDataMap, textureDataMap, *defaultEmissive);

    REQUIRE(realized.size() == 1);
    const RealizedMaterialCandidate& candidateA = realized.at(kMaterialA);
    REQUIRE(candidateA.newSampledTexture != nullptr);
    REQUIRE(candidateA.textureAssetId == kBaseColorTextureId);
    REQUIRE(candidateA.newNormalMapTexture != nullptr);
    REQUIRE(candidateA.normalMapTextureAssetId == kNormalMapTextureId);
    REQUIRE(candidateA.normalMapStagingBuffer.has_value());
    REQUIRE(candidateA.sampler != nullptr);
    REQUIRE(candidateA.material != nullptr);

    auto acquireResult = offscreenTarget->acquireTarget();
    REQUIRE(acquireResult.isOk());
    std::unique_ptr<atlantis::rhi::RenderTarget> target = std::move(acquireResult.value());
    auto submitResult = device->submit(std::move(commandList), *target);
    REQUIRE(submitResult.isOk());
    REQUIRE(device->waitIdle().isOk());

    for (auto& [assetId, candidate] : realized) {
      if (candidate.newSampledTexture) {
        sampledTextureResourceMap.emplace(candidate.textureAssetId, std::move(candidate.newSampledTexture));
      }
      if (candidate.newNormalMapTexture) {
        sampledTextureResourceMap.emplace(candidate.normalMapTextureAssetId, std::move(candidate.newNormalMapTexture));
      }
      samplerResourceMap.emplace(assetId, std::move(candidate.sampler));
      materialResourceMap.emplace(assetId, std::move(candidate.material));
    }
  }
  // Both textures published into the ONE shared map -- 2 entries total,
  // not one per material.
  REQUIRE(sampledTextureResourceMap.size() == 2);

  // ---- "Frame" 2: kMaterialB shares both AssetIds with kMaterialA --
  // neither texture is re-uploaded. ----
  {
    std::vector<AssetId> alreadyRealized;
    for (const auto& [id, material] : materialResourceMap) alreadyRealized.push_back(id);
    const std::vector<AssetId> pendingIds = computePendingMaterialIds({kMaterialA, kMaterialB}, alreadyRealized);
    REQUIRE(pendingIds == std::vector<AssetId>{kMaterialB});

    auto commandListResult = device->createCommandList();
    REQUIRE(commandListResult.isOk());
    std::unique_ptr<atlantis::rhi::CommandList> commandList = std::move(commandListResult.value());

    // Plan 0035 Milestone 2 (ADR-0081): the two new clearcoat trios are
    // dead-path filler for the identical reason as the call above.
    std::unordered_map<AssetId, RealizedMaterialCandidate> realized = realizePendingMaterials(
        *device, *commandList, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv,
        *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv,
        *pbrFragmentSpirv, *pbrNormalMapLayout, *pbrNormalMapVertexSpirv, *pbrNormalMapFragmentSpirv,
        *pbrNormalMapLayout, *pbrNormalMapVertexSpirv, *pbrNormalMapFragmentSpirv, *pbrLayout, *pbrVertexSpirv,
        *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv,
        // Plan 0035 Milestone 3 (ADR-0081): same dead-path sheen filler
        // as the call above.
        *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv,
        // Plan 0035 Milestone 4 (ADR-0081): same dead-path anisotropic
        // filler as the call above.
        *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv, *pbrLayout, *pbrVertexSpirv, *pbrFragmentSpirv,
        /*environmentEnabled=*/false, pendingIds, sampledTextureResourceMap, materialDataMap, textureDataMap, *defaultEmissive);

    REQUIRE(realized.size() == 1);
    const RealizedMaterialCandidate& candidateB = realized.at(kMaterialB);
    REQUIRE(candidateB.newSampledTexture == nullptr);
    REQUIRE(candidateB.newNormalMapTexture == nullptr);
    REQUIRE(candidateB.sampler != nullptr);
    REQUIRE(candidateB.material != nullptr);

    // No upload pass was recorded (both textures already dedupped) -- the
    // CommandList is submitted empty, matching Frame 1's own gate logic
    // ("realized" non-empty is still the correct publish gate; no waitIdle
    // is required here for a staging-buffer-free candidate, but calling it
    // is still safe and mirrors the fixed runFrame() gate above).
    auto acquireResult = offscreenTarget->acquireTarget();
    REQUIRE(acquireResult.isOk());
    std::unique_ptr<atlantis::rhi::RenderTarget> target = std::move(acquireResult.value());
    auto submitResult = device->submit(std::move(commandList), *target);
    REQUIRE(submitResult.isOk());
    REQUIRE(device->waitIdle().isOk());

    for (auto& [assetId, candidate] : realized) {
      samplerResourceMap.emplace(assetId, std::move(candidate.sampler));
      materialResourceMap.emplace(assetId, std::move(candidate.material));
    }
  }
  REQUIRE(sampledTextureResourceMap.size() == 2);  // still exactly 2 -- neither texture was re-uploaded
  REQUIRE(materialResourceMap.size() == 2);

  materialResourceMap.clear();
  samplerResourceMap.clear();
  sampledTextureResourceMap.clear();
  REQUIRE(device->waitIdle().isOk());
}

// Plan 0042 Milestone 3 (Plan 0042 Q2, option A, human-ruled 2026-09-24):
// createMesh() -- reached here through loadAndBakeScene()'s mesh
// loop -- now reads a layout's stride and location-0 position offset once,
// to compute the Mesh's bounds centre, and an empty layout is a checked
// programmer error. The meshes these tests load are cooked mesh
// artifacts, so the layout states the artifact's own vertex format.
namespace {
[[nodiscard]] atlantis::rhi::VertexInputLayout meshArtifactPositionLayout() {
  return atlantis::rhi::VertexInputLayout{
      .strideBytes = atlantis::asset_system::kMeshArtifactVertexStrideBytes,
      .attributes = {{.location = 0,
                      .offsetBytes = atlantis::asset_system::kMeshArtifactPositionOffsetBytes,
                      .format = atlantis::rhi::VertexAttributeFormat::Float3}}};
}
}  // namespace

// ---------------------------------------------------------------------
// Plan 0018 Milestone 11 regression coverage (PR #88 final review round):
// the three loadAndBakeScene() material-loop cases the Approved
// Plan Milestone 11 promised (a material that resolves and loads but
// whose own embedded textureAsset reference does not resolve also fails
// scene load fatally; a scene with a resolvable but unloadable material
// fails scene load fatally; two entities referencing the same material
// AssetId produce exactly one materialDataMap/textureDataMap entry each)
// were never actually added anywhere in this PR's own test tree. Unlike
// scene_load_tests.cpp's own GPU-independent (device=nullptr) coverage,
// these three genuinely require a real Device: reaching the material-
// loading loop at all requires every distinct mesh reference to have
// ALREADY loaded successfully (scene_load.cpp's own step (e) mesh loop
// runs, and must fully succeed -- calling the real, device-dereferencing
// createMesh() -- before the material loop begins), which a material=
// node own mandatory mesh= companion (the scene grammar never allows
// material= without mesh=) makes unavoidable.
// ---------------------------------------------------------------------

namespace {

namespace fs = std::filesystem;

using atlantis::asset_system::cookMaterial;
using atlantis::asset_system::cookScene;
using atlantis::asset_system::cookStaticMesh;
using atlantis::asset_system::cookTexture;
using atlantis::runtime::BootstrapConfig;
using atlantis::runtime::loadAndBakeScene;
using atlantis::runtime::RuntimeInitError;

// Per-process tag: catch_discover_tests runs each TEST_CASE in its own
// process under ctest -j, and the counter below restarts at 0 in each.
const std::string gProcessTag = std::to_string(std::random_device{}());
std::atomic<int> gScratchCounter{0};

struct TempDirGuard {
  fs::path path;
  explicit TempDirGuard(const std::string& label)
      : path(fs::temp_directory_path() / "atlantis_material_realization_gpu_tests" /
              (label + "_" + gProcessTag + "_" + std::to_string(gScratchCounter.fetch_add(1)))) {
    fs::create_directories(path);
  }
  ~TempDirGuard() {
    std::error_code ec;
    fs::remove_all(path, ec);
  }
  TempDirGuard(const TempDirGuard&) = delete;
  TempDirGuard& operator=(const TempDirGuard&) = delete;
};

void writeFile(const fs::path& path, const std::string& content) {
  fs::create_directories(path.parent_path());
  std::ofstream out(path, std::ios::binary | std::ios::trunc);
  out << content;
}


constexpr std::string_view kValidTriangleSource =
    "atlantis_static_mesh_source_version: 3\n"
    "vertex_count: 3\n"
    "index_count: 3\n"
    "vertex: 0.0 0.0 0.0 1.0 0.0 0.0 0.0 0.0 0.577350269 0.577350269 0.577350269\n"
    "vertex: 1.0 0.0 0.0 0.0 1.0 0.0 1.0 0.0 0.577350269 0.577350269 0.577350269\n"
    "vertex: 0.0 1.0 0.0 0.0 0.0 1.0 0.0 1.0 0.577350269 0.577350269 0.577350269\n"
    "index: 0 1 2\n";

struct CookedMeshFixture {
  fs::path artifactPath;
  fs::path metadataPath;
};

[[nodiscard]] CookedMeshFixture cookFixtureMesh(const fs::path& dir, const std::string& logicalPath) {
  const fs::path sourcePath = dir / "mesh_source" / (logicalPath + ".txt");
  writeFile(sourcePath, std::string(kValidTriangleSource));
  const fs::path artifactPath = dir / (logicalPath + ".amesh");
  const fs::path metadataPath = dir / (logicalPath + ".amesh.meta.txt");
  REQUIRE(cookStaticMesh(sourcePath.string(), logicalPath, testAssetGuid(logicalPath), artifactPath.string(), metadataPath.string()).isOk());
  return CookedMeshFixture{artifactPath, metadataPath};
}

struct CookedTextureFixture {
  fs::path artifactPath;
  fs::path metadataPath;
};

[[nodiscard]] CookedTextureFixture cookFixtureTexture(const fs::path& dir, const std::string& logicalPath) {
  constexpr std::uint32_t kTexExtent = 2;
  const std::vector<std::uint8_t> pixelBytes(static_cast<std::size_t>(kTexExtent) * kTexExtent * 4, 0x7F);
  const fs::path artifactPath = dir / (logicalPath + ".atex");
  const fs::path metadataPath = dir / (logicalPath + ".atex.meta.txt");
  REQUIRE(cookTexture(pixelBytes.data(), kTexExtent, kTexExtent, 4, atlantis::asset_system::TextureColorSpace::Unorm,
                       logicalPath, testAssetGuid(logicalPath), artifactPath, metadataPath)
              .isOk());
  return CookedTextureFixture{artifactPath, metadataPath};
}

struct CookedMaterialFixture {
  fs::path artifactPath;
  fs::path metadataPath;
};

[[nodiscard]] CookedMaterialFixture cookFixtureMaterial(const fs::path& dir, const std::string& logicalPath,
                                                          const std::string& textureLogicalPath) {
  const fs::path sourcePath = dir / "material_source" / (logicalPath + ".txt");
  writeFile(sourcePath, "atlantis_material_source_version: 10\n"
                        "kind: unlit_textured\n"
                        "texture: " + atlantis::asset_system::toString(testAssetGuid(textureLogicalPath)) + "\n"
                        "filter: linear\n"
                        "address_mode: repeat\n");
  const fs::path artifactPath = dir / (logicalPath + ".amaterial");
  const fs::path metadataPath = dir / (logicalPath + ".amaterial.meta.txt");
  REQUIRE(cookMaterial(sourcePath.string(), logicalPath, testAssetGuid(logicalPath), artifactPath.string(), metadataPath.string()).isOk());
  return CookedMaterialFixture{artifactPath, metadataPath};
}

// Plan 0023 Milestone 7 (ADR-0066 item 6): mirrors cookFixtureMaterial()
// above exactly, except kind: pbr_direct_lit and the full 8-line PBR
// grammar (Milestone 1) -- needed by the new PbrBaseColorTextureNotSrgb
// rejection test below, which requires a PbrDirectLit-kind material
// whose own resolved texture is deliberately Unorm, not Srgb.
[[nodiscard]] CookedMaterialFixture cookFixturePbrMaterial(const fs::path& dir, const std::string& logicalPath,
                                                            const std::string& textureLogicalPath) {
  const fs::path sourcePath = dir / "material_source" / (logicalPath + ".txt");
  writeFile(sourcePath, "atlantis_material_source_version: 10\n"
                        "kind: pbr_direct_lit\n"
                        "texture: " + atlantis::asset_system::toString(testAssetGuid(textureLogicalPath)) + "\n"
                        "filter: linear\n"
                        "address_mode: repeat\n"
                        "base_color_factor: 1.0 1.0 1.0 1.0\n"
                        "metallic_factor: 1.0\n"
                        "roughness_factor: 0.5\n");
  const fs::path artifactPath = dir / (logicalPath + ".amaterial");
  const fs::path metadataPath = dir / (logicalPath + ".amaterial.meta.txt");
  REQUIRE(cookMaterial(sourcePath.string(), logicalPath, testAssetGuid(logicalPath), artifactPath.string(), metadataPath.string()).isOk());
  return CookedMaterialFixture{artifactPath, metadataPath};
}

struct CookedSceneFixture {
  fs::path artifactPath;
  fs::path metadataPath;
};

// Every node names both a mesh and a material (materialLogicalPaths[i] for
// meshLogicalPaths[i]) -- the grammar never accepts material= without
// mesh= (Plan 0018 Section P6 own 13-token case).
[[nodiscard]] CookedSceneFixture cookFixtureSceneWithMaterials(
    const fs::path& dir, const std::vector<std::string>& meshLogicalPaths,
    const std::vector<std::string>& materialLogicalPaths) {
  REQUIRE(meshLogicalPaths.size() == materialLogicalPaths.size());
  std::string source = "atlantis_scene_source_version: 7\n";
  source += "node_count: " + std::to_string(meshLogicalPaths.size()) + "\n";
  source += "active_camera: none\n";
  for (std::size_t i = 0; i < meshLogicalPaths.size(); ++i) {
    source += "node: node_id=" + std::to_string(i + 1) + testNodeGuidToken(static_cast<std::uint32_t>(i + 1)) +
              " parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=" +
              atlantis::asset_system::toString(testAssetGuid(meshLogicalPaths[i])) + " material=" +
              atlantis::asset_system::toString(testAssetGuid(materialLogicalPaths[i])) + "\n";
  }
  const fs::path sourcePath = dir / "scene_with_material.scene.txt";
  writeFile(sourcePath, source);
  const fs::path artifactPath = dir / "scene_with_material.ascene";
  const fs::path metadataPath = dir / "scene_with_material.ascene.meta.txt";
  REQUIRE(cookScene(sourcePath.string(), testAssetGuid("scene"), artifactPath.string(), metadataPath.string()).isOk());
  return CookedSceneFixture{artifactPath, metadataPath};
}

[[nodiscard]] BootstrapConfig makeSceneConfig(const fs::path& catalogPath) {
  BootstrapConfig config;
  config.assetCatalogPath = catalogPath.string();
  config.sceneAsset = testAssetGuid("scene");
  return config;
}

}  // namespace

TEST_CASE("loadAndBakeScene: a material that resolves and loads but whose own embedded texture reference "
          "does not resolve fails scene load fatally with SceneDependencyUnresolved, a distinct code path from an "
          "unresolvable material AssetId itself",
          "[runtime][gpu][scene][material]") {
  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Material Realization GPU Tests (scene load)", .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());

  TempDirGuard dir("material_texture_unresolved");
  const CookedMeshFixture mesh = cookFixtureMesh(dir.path, "meshes/a.mesh.txt");
  // cookMaterial() never validates its own texture= reference existence
  // (ADR-0059 D6/D7) -- this material cooks and loads perfectly fine even
  // though "textures/never_declared.png" is never cooked or declared in the catalog.
  const CookedMaterialFixture material =
      cookFixtureMaterial(dir.path, "materials/a.material.txt", "textures/never_declared.png");
  const CookedSceneFixture scene =
      cookFixtureSceneWithMaterials(dir.path, {"meshes/a.mesh.txt"}, {"materials/a.material.txt"});

  atlantis::runtime::test_support::CatalogBuilder catalogBuilder(dir.path);
  catalogBuilder.addMesh("meshes/a.mesh.txt", mesh.artifactPath, mesh.metadataPath);
  catalogBuilder.addMaterial("materials/a.material.txt", material.artifactPath, material.metadataPath);
  // No catalog record for textures/never_declared.png at all.
  catalogBuilder.addScene("scene", scene, {});
  const BootstrapConfig config = makeSceneConfig(catalogBuilder.write());

  const auto result = loadAndBakeScene(config, device.get(), meshArtifactPositionLayout());
  REQUIRE(result.isErr());
  CHECK(result.error() == RuntimeInitError::SceneDependencyUnresolved);
}

TEST_CASE("loadAndBakeScene: a resolvable but unloadable material with a missing artifact fails scene load "
          "fatally with SceneDependencyLoadFailed",
          "[runtime][gpu][scene][material]") {
  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Material Realization GPU Tests (scene load)", .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());

  TempDirGuard dir("material_load_failed");
  const CookedMeshFixture mesh = cookFixtureMesh(dir.path, "meshes/a.mesh.txt");
  const CookedTextureFixture texture = cookFixtureTexture(dir.path, "textures/a.png");
  const CookedMaterialFixture material = cookFixtureMaterial(dir.path, "materials/a.material.txt", "textures/a.png");
  const CookedSceneFixture scene =
      cookFixtureSceneWithMaterials(dir.path, {"meshes/a.mesh.txt"}, {"materials/a.material.txt"});

  atlantis::runtime::test_support::CatalogBuilder catalogBuilder(dir.path);
  catalogBuilder.addMesh("meshes/a.mesh.txt", mesh.artifactPath, mesh.metadataPath);
  // Real metadata but a missing ARTIFACT path -- only read later, at
  // loadMaterialAsset() itself.
  catalogBuilder.addMaterial("materials/a.material.txt", dir.path / "does_not_exist.amaterial", material.metadataPath);
  catalogBuilder.addTexture("textures/a.png", texture.artifactPath, texture.metadataPath);
  catalogBuilder.addScene("scene", scene, {});
  const BootstrapConfig config = makeSceneConfig(catalogBuilder.write());

  const auto result = loadAndBakeScene(config, device.get(), meshArtifactPositionLayout());
  REQUIRE(result.isErr());
  CHECK(result.error() == RuntimeInitError::SceneDependencyLoadFailed);
}

TEST_CASE("loadAndBakeScene: two entities referencing the same material AssetId produce exactly one "
          "materialDataMap and textureDataMap entry each, the D10 CPU-load dedup contract",
          "[runtime][gpu][scene][material]") {
  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Material Realization GPU Tests (scene load)", .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());

  TempDirGuard dir("material_cpu_dedup");
  const CookedMeshFixture meshA = cookFixtureMesh(dir.path, "meshes/a.mesh.txt");
  const CookedMeshFixture meshB = cookFixtureMesh(dir.path, "meshes/b.mesh.txt");
  const CookedTextureFixture texture = cookFixtureTexture(dir.path, "textures/a.png");
  const CookedMaterialFixture material = cookFixtureMaterial(dir.path, "materials/a.material.txt", "textures/a.png");
  const CookedSceneFixture scene = cookFixtureSceneWithMaterials(
      dir.path, {"meshes/a.mesh.txt", "meshes/b.mesh.txt"},
      {"materials/a.material.txt", "materials/a.material.txt"});  // both nodes reference the SAME material AssetId

  atlantis::runtime::test_support::CatalogBuilder catalogBuilder(dir.path);
  catalogBuilder.addMesh("meshes/a.mesh.txt", meshA.artifactPath, meshA.metadataPath);
  catalogBuilder.addMesh("meshes/b.mesh.txt", meshB.artifactPath, meshB.metadataPath);
  catalogBuilder.addMaterial("materials/a.material.txt", material.artifactPath, material.metadataPath);
  catalogBuilder.addTexture("textures/a.png", texture.artifactPath, texture.metadataPath);
  catalogBuilder.addScene("scene", scene, {});
  const BootstrapConfig config = makeSceneConfig(catalogBuilder.write());

  auto result = loadAndBakeScene(config, device.get(), meshArtifactPositionLayout());
  REQUIRE(result.isOk());
  CHECK(result.value().meshResourceMap.size() == 2);   // two distinct meshes, not deduped
  CHECK(result.value().materialDataMap.size() == 1);   // one distinct material, deduped
  CHECK(result.value().textureDataMap.size() == 1);    // one distinct texture, deduped
  CHECK(atlantis::runtime::collectRenderables(result.value().scene).size() == 2);
}

TEST_CASE("loadAndBakeScene: a PbrDirectLit material whose own resolved base-color texture is Unorm, not "
          "Srgb, fails scene load fatally with PbrBaseColorTextureNotSrgb (ADR-0066 item 6)",
          "[runtime][gpu][scene][material][pbr]") {
  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Material Realization GPU Tests (PBR sRGB rejection)",
       .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());

  TempDirGuard dir("pbr_base_color_not_srgb");
  const CookedMeshFixture mesh = cookFixtureMesh(dir.path, "meshes/a.mesh.txt");
  // cookFixtureTexture() cooks an Unorm texture (its own fixed, existing
  // convention) -- deliberately the wrong color space for a
  // PbrDirectLit material's own base-color texture (ADR-0066 item 6).
  const CookedTextureFixture texture = cookFixtureTexture(dir.path, "textures/a.png");
  const CookedMaterialFixture material =
      cookFixturePbrMaterial(dir.path, "materials/a.material.txt", "textures/a.png");
  const CookedSceneFixture scene =
      cookFixtureSceneWithMaterials(dir.path, {"meshes/a.mesh.txt"}, {"materials/a.material.txt"});

  atlantis::runtime::test_support::CatalogBuilder catalogBuilder(dir.path);
  catalogBuilder.addMesh("meshes/a.mesh.txt", mesh.artifactPath, mesh.metadataPath);
  catalogBuilder.addMaterial("materials/a.material.txt", material.artifactPath, material.metadataPath);
  catalogBuilder.addTexture("textures/a.png", texture.artifactPath, texture.metadataPath);
  catalogBuilder.addScene("scene", scene, {});
  const BootstrapConfig config = makeSceneConfig(catalogBuilder.write());

  const auto result = loadAndBakeScene(config, device.get(), meshArtifactPositionLayout());
  REQUIRE(result.isErr());
  CHECK(result.error() == RuntimeInitError::PbrBaseColorTextureNotSrgb);
}

// ---------------------------------------------------------------------
// A real, pre-existing, PRE-Plan-0019 architectural ceiling -- FIXED by
// Spec 0021/ADR-0062/Plan 0021 (Descriptor Pool Capacity Foundation).
// Originally found and disclosed, not fixed, during Spec 0019's own
// final centralized review (see docs/plans/0019-lighting-foundation.md's own
// "Implementation Status Update" for that original finding).
//
// Root cause, as originally traced: VulkanDevice's own VkDescriptorPool
// was a single, Device-global, fixed-capacity pool -- maxSets = 4 --
// created exactly once and never resized, derived from Plan 0007
// Section 10's own now-stale "exactly one Material exists in steady
// state" assumption.
//
// Fixed by Spec 0021/ADR-0064: VulkanDevice now owns a growable set of
// descriptor pools (a fixed std::array<DescriptorPoolEntry, 4>, never a
// std::vector), scanning every existing pool in creation order before
// growing (geometric doubling: 4, 8, 16, 32, 64, 128, 256 -- 508 concurrent
// descriptor sets total since the ADR-0064 amendment of 2026-09-26) on real, observed VK_ERROR_OUT_OF_POOL_MEMORY/
// VK_ERROR_FRAGMENTED_POOL exhaustion. No RHI/Renderer/Material public
// API changed.
//
// Plan 0024 Milestone 6 (correction, ADR-0068 D-4): this TEST_CASE
// used to have a real-shape "Part 2" reconstructing the OLD 2*(N+1)
// format-change-window concurrent-descriptor-set scenario via
// rebuildMaterialsForFormatChange() -- retired along with that function
// (material_realization.h/.cpp's own comment there has the full
// reasoning): every geometry Pipeline now targets the fixed
// HdrFormat::Rgba16Float unconditionally and never participates in
// format-change rebuild at all, so there is no longer a "2*(N+1)
// concurrent old+new material batch" scenario to reconstruct. Only the
// low-level, kind-independent growth-mechanics probe below survives --
// see material_realization_gpu_tests.cpp's own new N=6 TEST_CASE
// (Milestone 8) for the real re-confirmation of D-4's own N+2/N+3
// formula against this exact growable pool mechanism.
// Plan 0026 Milestone 6: this TEST_CASE models the NO-ENVIRONMENT case --
// no sky Pipeline is ever created in this scenario, so its own N+2/N+3
// derivation remains exactly correct as written. See the sibling
// "N=6 HDR pipeline descriptor-set peak is exactly N+4 with an
// environment/sky Pipeline present" TEST_CASE below for the
// environment-enabled re-derivation.
TEST_CASE("N=6 HDR pipeline descriptor-set peak is exactly N+3 and succeeds against the real 508-set ceiling",
          "[runtime][gpu][material_realization][descriptor_pool_growth][hdr]") {
  using atlantis::vulkan_backend::detail::kDescriptorPoolMaxSetsByGeneration;

  constexpr std::size_t kMaterialPipelineCount = 6;
  constexpr std::size_t kFallbackPipelineCount = 1;
  constexpr std::size_t kSteadyOutputTransformPipelineCount = 1;
  constexpr std::size_t kTransientOutputTransformPipelineCount = 1;
  constexpr std::size_t kExpectedSteadySetCount = kMaterialPipelineCount + kFallbackPipelineCount +
                                                   kSteadyOutputTransformPipelineCount;
  constexpr std::size_t kExpectedPeakSetCount =
      kExpectedSteadySetCount + kTransientOutputTransformPipelineCount;
  static_assert(kExpectedSteadySetCount == 8);  // N + 2
  static_assert(kExpectedPeakSetCount == 9);    // N + 3

  const std::size_t totalDescriptorSetCapacity =
      std::accumulate(kDescriptorPoolMaxSetsByGeneration.begin(), kDescriptorPoolMaxSetsByGeneration.end(),
                      std::size_t{0});
  REQUIRE(totalDescriptorSetCapacity == 508);
  REQUIRE(kExpectedPeakSetCount < totalDescriptorSetCapacity);

  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis N=6 HDR Descriptor Pool GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());

  const auto fallbackVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.vert.spv");
  const auto fallbackFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.frag.spv");
  auto fallbackReflection =
      loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.vert.refl.json");
  REQUIRE(fallbackVertexSpirv.has_value());
  REQUIRE(fallbackFragmentSpirv.has_value());
  REQUIRE(fallbackReflection.isOk());
  const auto fallbackLayout = fallbackVertexLayout(fallbackReflection.value());
  REQUIRE(fallbackLayout.has_value());

  auto fallbackPipelineResult = device->createPipeline(
      {.vertexShader = {.spirvWords = fallbackVertexSpirv->data(), .wordCount = fallbackVertexSpirv->size()},
       .fragmentShader = {.spirvWords = fallbackFragmentSpirv->data(), .wordCount = fallbackFragmentSpirv->size()},
       .vertexInputLayout = *fallbackLayout,
       .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
       .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(float) * 16});
  REQUIRE(fallbackPipelineResult.isOk());
  std::unique_ptr<atlantis::rhi::Pipeline> fallbackPipeline = std::move(fallbackPipelineResult.value());
  REQUIRE(fallbackPipeline != nullptr);

  const auto materialVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.vert.spv");
  const auto materialFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.frag.spv");
  auto materialReflection = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) +
                                                    "/textured_quad.vert.refl.json");
  REQUIRE(materialVertexSpirv.has_value());
  REQUIRE(materialFragmentSpirv.has_value());
  REQUIRE(materialReflection.isOk());
  const auto materialLayout = unlitTexturedVertexLayout(materialReflection.value());
  REQUIRE(materialLayout.has_value());

  std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> materialPipelines;
  materialPipelines.reserve(kMaterialPipelineCount);
  for (std::size_t i = 0; i < kMaterialPipelineCount; ++i) {
    auto materialPipelineResult = device->createPipeline(
        {.vertexShader = {.spirvWords = materialVertexSpirv->data(), .wordCount = materialVertexSpirv->size()},
         .fragmentShader = {.spirvWords = materialFragmentSpirv->data(),
                             .wordCount = materialFragmentSpirv->size()},
         .vertexInputLayout = *materialLayout,
         .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
         .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
         .pushConstantSizeBytes = sizeof(float) * 16,
         .sampledTextureBindingCount = 1});
    REQUIRE(materialPipelineResult.isOk());
    materialPipelines.push_back(std::move(materialPipelineResult.value()));
  }
  REQUIRE(materialPipelines.size() == kMaterialPipelineCount);

  const auto makeOutputTransformPipeline = [&](const char* shaderDirectory, const char* shaderName,
                                                Format finalFormat) -> std::unique_ptr<atlantis::rhi::Pipeline> {
    const std::string shaderPrefix = std::string(shaderDirectory) + "/" + shaderName;
    const auto vertexSpirv = loadSpirvFile(shaderPrefix + ".vert.spv");
    const auto fragmentSpirv = loadSpirvFile(shaderPrefix + ".frag.spv");
    auto reflection = loadReflectionMetadata(shaderPrefix + ".vert.refl.json");
    REQUIRE(vertexSpirv.has_value());
    REQUIRE(fragmentSpirv.has_value());
    REQUIRE(reflection.isOk());
    const auto layout = outputTransformVertexLayout(reflection.value());
    REQUIRE(layout.has_value());
    auto result = device->createPipeline(
        {.vertexShader = {.spirvWords = vertexSpirv->data(), .wordCount = vertexSpirv->size()},
         .fragmentShader = {.spirvWords = fragmentSpirv->data(), .wordCount = fragmentSpirv->size()},
         .vertexInputLayout = *layout,
         .colorFormat = finalFormat,
         .pushConstantSizeBytes = 32,  // Spec 0220 (was 4, Plan 0031)
         .sampledTextureBindingCount = 1,
         .hasCameraUniformBinding = false,
         .hasDepthAttachment = false});
    REQUIRE(result.isOk());
    return std::move(result.value());
  };

  std::unique_ptr<atlantis::rhi::Pipeline> steadyOutputTransformPipeline = makeOutputTransformPipeline(
      ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "output_transform_unorm", Format::Rgba8Unorm);
  REQUIRE(steadyOutputTransformPipeline != nullptr);
  REQUIRE(1 + materialPipelines.size() + 1 == kExpectedSteadySetCount);

  // The second output-transform Pipeline is the prepared-but-not-yet-
  // swapped format-change candidate. All geometry Pipelines remain
  // alive and fixed at Rgba16Float; only these old/new output sets
  // coexist, producing the real N+3 peak.
  std::unique_ptr<atlantis::rhi::Pipeline> transientOutputTransformPipeline = makeOutputTransformPipeline(
      ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_SRGB_SHADER_DIR, "output_transform_srgb", Format::Rgba8Srgb);
  REQUIRE(transientOutputTransformPipeline != nullptr);
  REQUIRE(1 + materialPipelines.size() + 2 == kExpectedPeakSetCount);
  REQUIRE(device->waitIdle().isOk());
}

// Plan 0026 Milestone 6 (ADR-0071): re-derives the same N=6 scenario with
// one more fixed, never-rebuilt synthetic Pipeline standing in for the
// sky Pipeline (created once at startup alongside fallbackMaterial_,
// runtime_application.cpp Step 4d -- never participates in format-change
// rebuild, exactly like fallbackMaterial_ itself) -- proving the real,
// environment-enabled steady-state/peak formula against the same real
// 508-set ceiling.
TEST_CASE("N=6 HDR pipeline descriptor-set peak is exactly N+4 with an environment/sky Pipeline present",
          "[runtime][gpu][material_realization][descriptor_pool_growth][hdr][sky]") {
  using atlantis::vulkan_backend::detail::kDescriptorPoolMaxSetsByGeneration;

  constexpr std::size_t kMaterialPipelineCount = 6;
  constexpr std::size_t kFallbackPipelineCount = 1;
  constexpr std::size_t kSkyPipelineCount = 1;
  constexpr std::size_t kSteadyOutputTransformPipelineCount = 1;
  constexpr std::size_t kTransientOutputTransformPipelineCount = 1;
  constexpr std::size_t kExpectedSteadySetCount =
      kMaterialPipelineCount + kFallbackPipelineCount + kSkyPipelineCount + kSteadyOutputTransformPipelineCount;
  constexpr std::size_t kExpectedPeakSetCount = kExpectedSteadySetCount + kTransientOutputTransformPipelineCount;
  static_assert(kExpectedSteadySetCount == 9);  // N + 3
  static_assert(kExpectedPeakSetCount == 10);   // N + 4

  const std::size_t totalDescriptorSetCapacity =
      std::accumulate(kDescriptorPoolMaxSetsByGeneration.begin(), kDescriptorPoolMaxSetsByGeneration.end(),
                      std::size_t{0});
  REQUIRE(totalDescriptorSetCapacity == 508);
  REQUIRE(kExpectedPeakSetCount < totalDescriptorSetCapacity);

  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis N=6 HDR+Sky Descriptor Pool GPU Test", .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());

  const auto fallbackVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.vert.spv");
  const auto fallbackFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.frag.spv");
  auto fallbackReflection =
      loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.vert.refl.json");
  REQUIRE(fallbackVertexSpirv.has_value());
  REQUIRE(fallbackFragmentSpirv.has_value());
  REQUIRE(fallbackReflection.isOk());
  const auto fallbackLayout = fallbackVertexLayout(fallbackReflection.value());
  REQUIRE(fallbackLayout.has_value());

  auto fallbackPipelineResult = device->createPipeline(
      {.vertexShader = {.spirvWords = fallbackVertexSpirv->data(), .wordCount = fallbackVertexSpirv->size()},
       .fragmentShader = {.spirvWords = fallbackFragmentSpirv->data(), .wordCount = fallbackFragmentSpirv->size()},
       .vertexInputLayout = *fallbackLayout,
       .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
       .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(float) * 16});
  REQUIRE(fallbackPipelineResult.isOk());
  std::unique_ptr<atlantis::rhi::Pipeline> fallbackPipeline = std::move(fallbackPipelineResult.value());
  REQUIRE(fallbackPipeline != nullptr);

  const auto materialVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.vert.spv");
  const auto materialFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.frag.spv");
  auto materialReflection = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) +
                                                    "/textured_quad.vert.refl.json");
  REQUIRE(materialVertexSpirv.has_value());
  REQUIRE(materialFragmentSpirv.has_value());
  REQUIRE(materialReflection.isOk());
  const auto materialLayout = unlitTexturedVertexLayout(materialReflection.value());
  REQUIRE(materialLayout.has_value());

  std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> materialPipelines;
  materialPipelines.reserve(kMaterialPipelineCount);
  for (std::size_t i = 0; i < kMaterialPipelineCount; ++i) {
    auto materialPipelineResult = device->createPipeline(
        {.vertexShader = {.spirvWords = materialVertexSpirv->data(), .wordCount = materialVertexSpirv->size()},
         .fragmentShader = {.spirvWords = materialFragmentSpirv->data(),
                             .wordCount = materialFragmentSpirv->size()},
         .vertexInputLayout = *materialLayout,
         .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
         .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
         .pushConstantSizeBytes = sizeof(float) * 16,
         .sampledTextureBindingCount = 1});
    REQUIRE(materialPipelineResult.isOk());
    materialPipelines.push_back(std::move(materialPipelineResult.value()));
  }
  REQUIRE(materialPipelines.size() == kMaterialPipelineCount);

  // The sky Pipeline (ADR-0071 P3): sampledTextureBindingCount = 1 (the
  // environment cubemap), depthWriteEnabled = false -- its own real
  // shape, reusing the fixed fullscreen-triangle vertex schema like the
  // output-transform Pipelines below.
  const auto skyVertexSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_SKY_SHADER_DIR) + "/sky.vert.spv");
  const auto skyFragmentSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_SKY_SHADER_DIR) + "/sky.frag.spv");
  auto skyReflection = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_SKY_SHADER_DIR) + "/sky.vert.refl.json");
  REQUIRE(skyVertexSpirv.has_value());
  REQUIRE(skyFragmentSpirv.has_value());
  REQUIRE(skyReflection.isOk());
  const auto skyLayout = outputTransformVertexLayout(skyReflection.value());
  REQUIRE(skyLayout.has_value());

  auto skyPipelineResult = device->createPipeline(
      {.vertexShader = {.spirvWords = skyVertexSpirv->data(), .wordCount = skyVertexSpirv->size()},
       .fragmentShader = {.spirvWords = skyFragmentSpirv->data(), .wordCount = skyFragmentSpirv->size()},
       .vertexInputLayout = *skyLayout,
       .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
       .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
       .sampledTextureBindingCount = 1,
       .hasDepthAttachment = true,
       .depthWriteEnabled = false});
  REQUIRE(skyPipelineResult.isOk());
  std::unique_ptr<atlantis::rhi::Pipeline> skyPipeline = std::move(skyPipelineResult.value());
  REQUIRE(skyPipeline != nullptr);

  const auto makeOutputTransformPipeline = [&](const char* shaderDirectory, const char* shaderName,
                                                Format finalFormat) -> std::unique_ptr<atlantis::rhi::Pipeline> {
    const std::string shaderPrefix = std::string(shaderDirectory) + "/" + shaderName;
    const auto vertexSpirv = loadSpirvFile(shaderPrefix + ".vert.spv");
    const auto fragmentSpirv = loadSpirvFile(shaderPrefix + ".frag.spv");
    auto reflection = loadReflectionMetadata(shaderPrefix + ".vert.refl.json");
    REQUIRE(vertexSpirv.has_value());
    REQUIRE(fragmentSpirv.has_value());
    REQUIRE(reflection.isOk());
    const auto layout = outputTransformVertexLayout(reflection.value());
    REQUIRE(layout.has_value());
    auto result = device->createPipeline(
        {.vertexShader = {.spirvWords = vertexSpirv->data(), .wordCount = vertexSpirv->size()},
         .fragmentShader = {.spirvWords = fragmentSpirv->data(), .wordCount = fragmentSpirv->size()},
         .vertexInputLayout = *layout,
         .colorFormat = finalFormat,
         .pushConstantSizeBytes = 32,  // Spec 0220 (was 4, Plan 0031)
         .sampledTextureBindingCount = 1,
         .hasCameraUniformBinding = false,
         .hasDepthAttachment = false});
    REQUIRE(result.isOk());
    return std::move(result.value());
  };

  std::unique_ptr<atlantis::rhi::Pipeline> steadyOutputTransformPipeline = makeOutputTransformPipeline(
      ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "output_transform_unorm", Format::Rgba8Unorm);
  REQUIRE(steadyOutputTransformPipeline != nullptr);
  REQUIRE(1 + materialPipelines.size() + 1 + 1 == kExpectedSteadySetCount);

  // The second output-transform Pipeline is the prepared-but-not-yet-
  // swapped format-change candidate -- the sky Pipeline above is never
  // rebuilt by this event (P5), so only the output-transform old/new
  // pair coexists, producing the real N+4 peak.
  std::unique_ptr<atlantis::rhi::Pipeline> transientOutputTransformPipeline = makeOutputTransformPipeline(
      ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_SRGB_SHADER_DIR, "output_transform_srgb", Format::Rgba8Srgb);
  REQUIRE(transientOutputTransformPipeline != nullptr);
  REQUIRE(1 + materialPipelines.size() + 1 + 2 == kExpectedPeakSetCount);
  REQUIRE(device->waitIdle().isOk());
}

// Plan 0027 Milestone 7 (ADR-0072 D-7): two more fixed, never-rebuilt
// Pipelines, both always present -- the sky Pipeline (environment
// configured) AND the shadow-casting Pipeline (unconditional, ADR-0072
// D-1). Mirrors the N+4-with-sky TEST_CASE above, with both
// kSkyPipelineCount and kShadowCastPipelineCount terms added to the
// sums -- this is the real N+4/N+5 combination Runtime actually reaches
// once both an environment and shadow infrastructure exist together,
// not shadow-cast alone (which would only reach N+3/N+4, already
// covered by the no-sky case above).
TEST_CASE("N=6 HDR pipeline descriptor-set peak is exactly N+4/N+5 with both a sky and a shadow-cast Pipeline "
          "present",
          "[runtime][gpu][material_realization][descriptor_pool_growth][hdr][sky][shadow_map]") {
  using atlantis::vulkan_backend::detail::kDescriptorPoolMaxSetsByGeneration;

  constexpr std::size_t kMaterialPipelineCount = 6;
  constexpr std::size_t kFallbackPipelineCount = 1;
  constexpr std::size_t kSkyPipelineCount = 1;
  constexpr std::size_t kShadowCastPipelineCount = 1;
  constexpr std::size_t kSteadyOutputTransformPipelineCount = 1;
  constexpr std::size_t kTransientOutputTransformPipelineCount = 1;
  constexpr std::size_t kExpectedSteadySetCount = kMaterialPipelineCount + kFallbackPipelineCount +
                                                   kSkyPipelineCount + kShadowCastPipelineCount +
                                                   kSteadyOutputTransformPipelineCount;
  constexpr std::size_t kExpectedPeakSetCount = kExpectedSteadySetCount + kTransientOutputTransformPipelineCount;
  static_assert(kExpectedSteadySetCount == 10);  // N + 4
  static_assert(kExpectedPeakSetCount == 11);    // N + 5

  const std::size_t totalDescriptorSetCapacity = std::accumulate(
      kDescriptorPoolMaxSetsByGeneration.begin(), kDescriptorPoolMaxSetsByGeneration.end(), std::size_t{0});
  REQUIRE(totalDescriptorSetCapacity == 508);
  REQUIRE(kExpectedPeakSetCount < totalDescriptorSetCapacity);

  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis N=6 HDR+Sky+ShadowCast Descriptor Pool GPU Test",
       .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());

  const auto fallbackVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.vert.spv");
  const auto fallbackFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.frag.spv");
  auto fallbackReflection =
      loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.vert.refl.json");
  REQUIRE(fallbackVertexSpirv.has_value());
  REQUIRE(fallbackFragmentSpirv.has_value());
  REQUIRE(fallbackReflection.isOk());
  const auto fallbackLayout = fallbackVertexLayout(fallbackReflection.value());
  REQUIRE(fallbackLayout.has_value());

  auto fallbackPipelineResult = device->createPipeline(
      {.vertexShader = {.spirvWords = fallbackVertexSpirv->data(), .wordCount = fallbackVertexSpirv->size()},
       .fragmentShader = {.spirvWords = fallbackFragmentSpirv->data(), .wordCount = fallbackFragmentSpirv->size()},
       .vertexInputLayout = *fallbackLayout,
       .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
       .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(float) * 16});
  REQUIRE(fallbackPipelineResult.isOk());
  std::unique_ptr<atlantis::rhi::Pipeline> fallbackPipeline = std::move(fallbackPipelineResult.value());
  REQUIRE(fallbackPipeline != nullptr);

  const auto materialVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.vert.spv");
  const auto materialFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) + "/textured_quad.frag.spv");
  auto materialReflection = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_UNLIT_TEXTURED_SHADER_DIR) +
                                                    "/textured_quad.vert.refl.json");
  REQUIRE(materialVertexSpirv.has_value());
  REQUIRE(materialFragmentSpirv.has_value());
  REQUIRE(materialReflection.isOk());
  const auto materialLayout = unlitTexturedVertexLayout(materialReflection.value());
  REQUIRE(materialLayout.has_value());

  std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> materialPipelines;
  materialPipelines.reserve(kMaterialPipelineCount);
  for (std::size_t i = 0; i < kMaterialPipelineCount; ++i) {
    auto materialPipelineResult = device->createPipeline(
        {.vertexShader = {.spirvWords = materialVertexSpirv->data(), .wordCount = materialVertexSpirv->size()},
         .fragmentShader = {.spirvWords = materialFragmentSpirv->data(),
                             .wordCount = materialFragmentSpirv->size()},
         .vertexInputLayout = *materialLayout,
         .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
         .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
         .pushConstantSizeBytes = sizeof(float) * 16,
         .sampledTextureBindingCount = 1});
    REQUIRE(materialPipelineResult.isOk());
    materialPipelines.push_back(std::move(materialPipelineResult.value()));
  }
  REQUIRE(materialPipelines.size() == kMaterialPipelineCount);

  // The sky Pipeline (ADR-0071 P3) -- same real shape as the N+4-with-sky
  // TEST_CASE above.
  const auto skyVertexSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_SKY_SHADER_DIR) + "/sky.vert.spv");
  const auto skyFragmentSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_SKY_SHADER_DIR) + "/sky.frag.spv");
  auto skyReflection = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_SKY_SHADER_DIR) + "/sky.vert.refl.json");
  REQUIRE(skyVertexSpirv.has_value());
  REQUIRE(skyFragmentSpirv.has_value());
  REQUIRE(skyReflection.isOk());
  const auto skyLayout = outputTransformVertexLayout(skyReflection.value());
  REQUIRE(skyLayout.has_value());

  auto skyPipelineResult = device->createPipeline(
      {.vertexShader = {.spirvWords = skyVertexSpirv->data(), .wordCount = skyVertexSpirv->size()},
       .fragmentShader = {.spirvWords = skyFragmentSpirv->data(), .wordCount = skyFragmentSpirv->size()},
       .vertexInputLayout = *skyLayout,
       .colorFormat = atlantis::rhi::HdrFormat::Rgba16Float,
       .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
       .sampledTextureBindingCount = 1,
       .hasDepthAttachment = true,
       .depthWriteEnabled = false});
  REQUIRE(skyPipelineResult.isOk());
  std::unique_ptr<atlantis::rhi::Pipeline> skyPipeline = std::move(skyPipelineResult.value());
  REQUIRE(skyPipeline != nullptr);

  // The shadow-casting Pipeline (ADR-0072 D-1/D-3): depth-only
  // (hasColorAttachment = false), no sampled-texture binding at all
  // (sampledTextureBindingCount = 0) -- its own real shape.
  const auto shadowCastVertexSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.vert.spv");
  const auto shadowCastFragmentSpirv =
      loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) + "/shadow_cast.frag.spv");
  auto shadowCastReflection = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_SHADOW_CAST_SHADER_DIR) +
                                                      "/shadow_cast.vert.refl.json");
  REQUIRE(shadowCastVertexSpirv.has_value());
  REQUIRE(shadowCastFragmentSpirv.has_value());
  REQUIRE(shadowCastReflection.isOk());
  const auto shadowCastLayout = shadowCastVertexLayout(shadowCastReflection.value());
  REQUIRE(shadowCastLayout.has_value());

  auto shadowCastPipelineResult = device->createPipeline(
      {.vertexShader = {.spirvWords = shadowCastVertexSpirv->data(), .wordCount = shadowCastVertexSpirv->size()},
       .fragmentShader = {.spirvWords = shadowCastFragmentSpirv->data(),
                           .wordCount = shadowCastFragmentSpirv->size()},
       .vertexInputLayout = *shadowCastLayout,
       .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
       .pushConstantSizeBytes = sizeof(float) * 16,
       .sampledTextureBindingCount = 0,
       .hasCameraUniformBinding = true,
       .hasDepthAttachment = true,
       .depthWriteEnabled = true,
       .hasColorAttachment = false});
  REQUIRE(shadowCastPipelineResult.isOk());
  std::unique_ptr<atlantis::rhi::Pipeline> shadowCastPipeline = std::move(shadowCastPipelineResult.value());
  REQUIRE(shadowCastPipeline != nullptr);

  const auto makeOutputTransformPipelineForShadowCastTest =
      [&](const char* shaderDirectory, const char* shaderName, Format finalFormat) -> std::unique_ptr<atlantis::rhi::Pipeline> {
    const std::string shaderPrefix = std::string(shaderDirectory) + "/" + shaderName;
    const auto vertexSpirv = loadSpirvFile(shaderPrefix + ".vert.spv");
    const auto fragmentSpirv = loadSpirvFile(shaderPrefix + ".frag.spv");
    auto reflection = loadReflectionMetadata(shaderPrefix + ".vert.refl.json");
    REQUIRE(vertexSpirv.has_value());
    REQUIRE(fragmentSpirv.has_value());
    REQUIRE(reflection.isOk());
    const auto layout = outputTransformVertexLayout(reflection.value());
    REQUIRE(layout.has_value());
    auto result = device->createPipeline(
        {.vertexShader = {.spirvWords = vertexSpirv->data(), .wordCount = vertexSpirv->size()},
         .fragmentShader = {.spirvWords = fragmentSpirv->data(), .wordCount = fragmentSpirv->size()},
         .vertexInputLayout = *layout,
         .colorFormat = finalFormat,
         .pushConstantSizeBytes = 32,  // Spec 0220 (was 4, Plan 0031)
         .sampledTextureBindingCount = 1,
         .hasCameraUniformBinding = false,
         .hasDepthAttachment = false});
    REQUIRE(result.isOk());
    return std::move(result.value());
  };

  std::unique_ptr<atlantis::rhi::Pipeline> steadyOutputTransformPipeline = makeOutputTransformPipelineForShadowCastTest(
      ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "output_transform_unorm", Format::Rgba8Unorm);
  REQUIRE(steadyOutputTransformPipeline != nullptr);
  REQUIRE(1 + materialPipelines.size() + 1 + 1 + 1 == kExpectedSteadySetCount);

  // The second output-transform Pipeline is the prepared-but-not-yet-
  // swapped format-change candidate -- neither the sky nor the
  // shadow-casting Pipeline above is ever rebuilt by this event, so
  // only the output-transform old/new pair coexists, producing the
  // real N+5 peak.
  std::unique_ptr<atlantis::rhi::Pipeline> transientOutputTransformPipeline =
      makeOutputTransformPipelineForShadowCastTest(ATLANTIS_RUNTIME_OUTPUT_TRANSFORM_SRGB_SHADER_DIR,
                                                    "output_transform_srgb", Format::Rgba8Srgb);
  REQUIRE(transientOutputTransformPipeline != nullptr);
  REQUIRE(1 + materialPipelines.size() + 1 + 1 + 2 == kExpectedPeakSetCount);
  REQUIRE(device->waitIdle().isOk());
}

TEST_CASE("A real Vulkan Device's own descriptor pool grows past its own historical maxSets = 4 ceiling "
          "(Spec 0021/ADR-0064/Plan 0021 fix -- formerly a documented known limitation since Plan 0018)",
          "[runtime][gpu][material_realization][descriptor_pool_growth]") {
  // The low-level, kind-independent probe -- confirms growth actually
  // engages past the historical maxSets = 4 ceiling, entirely
  // independent of MaterialKind, Material, or format-change machinery.
  // 7 Pipelines: the first 4 exhaust generation-0's own capacity; the
  // 5th-7th only succeed if a second pool (generation 1, maxSets = 8)
  // was actually created and used -- proving growth engaged, not merely
  // that the historical ceiling stopped being hit by coincidence.
  {
    auto deviceResult = atlantis::vulkan_backend::createDevice(
        {.applicationName = "Atlantis Descriptor Pool Growth Probe", .enableValidationLayers = true});
    REQUIRE(deviceResult.isOk());
    std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());

    auto vertexSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.vert.spv");
    auto fragmentSpirv = loadSpirvFile(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.frag.spv");
    REQUIRE(vertexSpirv.has_value());
    REQUIRE(fragmentSpirv.has_value());
    auto vertexReflectionResult =
        loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_SHADER_DIR) + "/minimal_mesh.vert.refl.json");
    REQUIRE(vertexReflectionResult.isOk());
    const auto layout = fallbackVertexLayout(vertexReflectionResult.value());
    REQUIRE(layout.has_value());

    std::vector<std::unique_ptr<atlantis::rhi::Pipeline>> pipelines;
    for (int i = 0; i < 7; ++i) {
      auto result = device->createPipeline(
          {.vertexShader = {.spirvWords = vertexSpirv->data(), .wordCount = vertexSpirv->size()},
           .fragmentShader = {.spirvWords = fragmentSpirv->data(), .wordCount = fragmentSpirv->size()},
           .vertexInputLayout = *layout,
           .colorFormat = atlantis::rhi::Format::Rgba8Unorm,
           .depthFormat = atlantis::rhi::DepthFormat::D32Sfloat,
           .pushConstantSizeBytes = sizeof(float) * 16});
      // Every one of the 7 must succeed -- the 5th-7th only can if
      // growth (a second pool) actually happened.
      REQUIRE(result.isOk());
      pipelines.push_back(std::move(result.value()));
    }
    REQUIRE(device->waitIdle().isOk());
  }
}

TEST_CASE("Spec 0288: loadAndBakeScene accepts standalone shared ARM & v15 foliage and rejects sRGB or wrong managed roles",
          "[runtime][gpu][scene][material][spec0288]") {
  namespace as = atlantis::asset_system;
  auto deviceResult = atlantis::vulkan_backend::createDevice(
      {.applicationName = "Atlantis Spec 0288 Scene Load GPU Tests", .enableValidationLayers = true});
  REQUIRE(deviceResult.isOk());
  std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());

  TempDirGuard dir("spec0288_scene_load");
  const CookedMeshFixture mesh = cookFixtureMesh(dir.path, "meshes/quad.mesh.txt");

  const auto cookColoredTex = [&](const std::string& logicalPath, as::TextureColorSpace cs,
                                  std::array<std::uint8_t, 4> rgba) {
    constexpr std::uint32_t kExtent = 2;
    std::vector<std::uint8_t> pixels(kExtent * kExtent * 4);
    for (std::size_t i = 0; i < pixels.size(); i += 4) {
      for (std::size_t c = 0; c < 4; ++c) pixels[i + c] = rgba[c];
    }
    const fs::path artifactPath = dir.path / (logicalPath + ".atex");
    const fs::path metadataPath = dir.path / (logicalPath + ".atex.meta.txt");
    REQUIRE(cookTexture(pixels.data(), kExtent, kExtent, 4, cs, logicalPath, testAssetGuid(logicalPath), artifactPath,
                        metadataPath)
                .isOk());
    return CookedTextureFixture{artifactPath, metadataPath};
  };

  const auto baseTex = cookColoredTex("textures/leaf_base.png", as::TextureColorSpace::Srgb, {110, 160, 80, 255});
  const auto normalTex = cookColoredTex("textures/leaf_nor.png", as::TextureColorSpace::Unorm, {128, 128, 255, 255});
  const auto armTex = cookColoredTex("textures/leaf_arm.png", as::TextureColorSpace::Unorm, {210, 170, 0, 255});
  const auto badSrgbArm = cookColoredTex("textures/bad_srgb.png", as::TextureColorSpace::Srgb, {210, 170, 0, 255});

  const auto cookCustomMat = [&](const std::string& logicalPath, const std::string& sourceText) {
    const fs::path sourcePath = dir.path / "mat_src" / (logicalPath + ".txt");
    writeFile(sourcePath, sourceText);
    const fs::path artifactPath = dir.path / (logicalPath + ".amaterial");
    const fs::path metadataPath = dir.path / (logicalPath + ".amaterial.meta.txt");
    REQUIRE(cookMaterial(sourcePath.string(), logicalPath, testAssetGuid(logicalPath), artifactPath.string(),
                         metadataPath.string())
                .isOk());
    return CookedMaterialFixture{artifactPath, metadataPath};
  };

  // 1. Happy path: standalone assets:* v15 (Mask + normal + shared ARM + mirrorBackfaceNormal).
  const auto foliageMat = cookCustomMat(
      "materials/fern.material.txt",
      "atlantis_material_source_version: 15\n"
      "kind: pbr_direct_lit\n"
      "texture: " + as::toString(testAssetGuid("textures/leaf_base.png")) + "\n"
      "filter: linear\naddress_mode: repeat\n"
      "base_color_factor: 1 1 1 1\nmetallic_factor: 1\nroughness_factor: 1\n"
      "alpha_mode: mask\nalpha_cutoff: 0.45\n"
      "normal_map: " + as::toString(testAssetGuid("textures/leaf_nor.png")) + "\n"
      "metallic_roughness_map_asset: " + as::toString(testAssetGuid("textures/leaf_arm.png")) + "\n"
      "occlusion_map_asset: " + as::toString(testAssetGuid("textures/leaf_arm.png")) + "\n"
      "backface_normal: mirror\n");
  const auto scene = cookFixtureSceneWithMaterials(dir.path, {"meshes/quad.mesh.txt"}, {"materials/fern.material.txt"});

  const auto writeCatalog = [&](const std::vector<as::AssetCatalogRecord>& records, const std::string& name) {
    const fs::path path = dir.path / name;
    writeFile(path, as::serializeAssetCatalog(records));
    return path;
  };
  const auto makeRec = [&](as::CatalogAssetType type, as::CatalogRoot root, const std::string& logicalPath,
                           const fs::path& artifact, const fs::path& meta, std::uint32_t artSchema,
                           std::optional<std::uint32_t> srcSchema, std::vector<as::AssetGuid> deps) {
    as::AssetCatalogRecord r;
    r.guid = testAssetGuid(logicalPath);
    r.assetId = as::assetKey(r.guid);
    r.type = type;
    r.source = {root, logicalPath, ""};
    r.artifact = fs::relative(artifact, dir.path).generic_string();
    r.metadata = fs::relative(meta, dir.path).generic_string();
    r.artifactSchema = artSchema;
    r.sourceSchema = srcSchema;
    r.tool = "test";
    r.dependencies = std::move(deps);
    return r;
  };

  const fs::path okCatalog = writeCatalog(
      {makeRec(as::CatalogAssetType::Scene, as::CatalogRoot::Assets, "scene", scene.artifactPath, scene.metadataPath,
               as::kSceneArtifactSchemaVersion, std::nullopt,
               {testAssetGuid("meshes/quad.mesh.txt"), testAssetGuid("materials/fern.material.txt")}),
       makeRec(as::CatalogAssetType::Mesh, as::CatalogRoot::Assets, "meshes/quad.mesh.txt", mesh.artifactPath,
               mesh.metadataPath, as::kMeshArtifactSchemaVersion, std::nullopt, {}),
       makeRec(as::CatalogAssetType::Material, as::CatalogRoot::Assets, "materials/fern.material.txt",
               foliageMat.artifactPath, foliageMat.metadataPath, as::kMappedMirrorMaterialArtifactSchemaVersion,
               as::kMappedMirrorMaterialSourceSchemaVersion,
               {testAssetGuid("textures/leaf_base.png"), testAssetGuid("textures/leaf_nor.png"),
                testAssetGuid("textures/leaf_arm.png")}),
       makeRec(as::CatalogAssetType::Texture, as::CatalogRoot::Assets, "textures/leaf_base.png", baseTex.artifactPath,
               baseTex.metadataPath, as::kTextureArtifactSchemaVersion, std::nullopt, {}),
       makeRec(as::CatalogAssetType::Texture, as::CatalogRoot::Assets, "textures/leaf_nor.png", normalTex.artifactPath,
               normalTex.metadataPath, as::kTextureArtifactSchemaVersion, std::nullopt, {}),
       makeRec(as::CatalogAssetType::Texture, as::CatalogRoot::Assets, "textures/leaf_arm.png", armTex.artifactPath,
               armTex.metadataPath, as::kTextureArtifactSchemaVersion, std::nullopt, {})},
      "ok_catalog.txt");

  const auto loaded = loadAndBakeScene(makeSceneConfig(okCatalog), device.get(), meshArtifactPositionLayout());
  REQUIRE(loaded.isOk());
  CHECK(loaded.value().textureDataMap.size() == 3);  // shared ARM deduplicated to one entry
  const auto& loadedMat = loaded.value().materialDataMap.at(as::assetKey(testAssetGuid("materials/fern.material.txt")));
  CHECK(loadedMat.metallicRoughnessMap == as::assetKey(testAssetGuid("textures/leaf_arm.png")));
  CHECK(loadedMat.occlusionMap == loadedMat.metallicRoughnessMap);
  CHECK(loadedMat.mirrorBackfaceNormal == as::MirrorBackfaceSwitch::On);

  // 2. sRGB texture in metallicRoughnessMap slot must fail closed with SceneDependencyLoadFailed.
  const auto srgbBadMat = cookCustomMat(
      "materials/bad_srgb.material.txt",
      "atlantis_material_source_version: 11\n"
      "kind: pbr_direct_lit\n"
      "texture: " + as::toString(testAssetGuid("textures/leaf_base.png")) + "\n"
      "filter: linear\naddress_mode: repeat\n"
      "base_color_factor: 1 1 1 1\nmetallic_factor: 1\nroughness_factor: 1\n"
      "metallic_roughness_map_asset: " + as::toString(testAssetGuid("textures/bad_srgb.png")) + "\n");
  const auto srgbScene =
      cookFixtureSceneWithMaterials(dir.path, {"meshes/quad.mesh.txt"}, {"materials/bad_srgb.material.txt"});
  const fs::path srgbBadCatalog = writeCatalog(
      {makeRec(as::CatalogAssetType::Scene, as::CatalogRoot::Assets, "scene", srgbScene.artifactPath,
               srgbScene.metadataPath, as::kSceneArtifactSchemaVersion, std::nullopt,
               {testAssetGuid("meshes/quad.mesh.txt"), testAssetGuid("materials/bad_srgb.material.txt")}),
       makeRec(as::CatalogAssetType::Mesh, as::CatalogRoot::Assets, "meshes/quad.mesh.txt", mesh.artifactPath,
               mesh.metadataPath, as::kMeshArtifactSchemaVersion, std::nullopt, {}),
       makeRec(as::CatalogAssetType::Material, as::CatalogRoot::Assets, "materials/bad_srgb.material.txt",
               srgbBadMat.artifactPath, srgbBadMat.metadataPath, as::kMappedMaterialArtifactSchemaVersion, 11u,
               {testAssetGuid("textures/leaf_base.png"), testAssetGuid("textures/bad_srgb.png")}),
       makeRec(as::CatalogAssetType::Texture, as::CatalogRoot::Assets, "textures/leaf_base.png", baseTex.artifactPath,
               baseTex.metadataPath, as::kTextureArtifactSchemaVersion, std::nullopt, {}),
       makeRec(as::CatalogAssetType::Texture, as::CatalogRoot::Assets, "textures/bad_srgb.png", badSrgbArm.artifactPath,
               badSrgbArm.metadataPath, as::kTextureArtifactSchemaVersion, std::nullopt, {})},
      "srgb_bad_catalog.txt");
  const auto srgbResult = loadAndBakeScene(makeSceneConfig(srgbBadCatalog), device.get(), meshArtifactPositionLayout());
  REQUIRE(srgbResult.isErr());
  CHECK(srgbResult.error() == RuntimeInitError::SceneDependencyLoadFailed);

  // 3. Managed content:texture_sample/source.png in metallicRoughnessMap slot must still fail closed.
  const auto managedWrongTex = cookColoredTex("texture_sample/source.png", as::TextureColorSpace::Unorm, {255, 128, 0, 255});
  const auto managedBadMat = cookCustomMat(
      "materials/bad_managed.material.txt",
      "atlantis_material_source_version: 11\n"
      "kind: pbr_direct_lit\n"
      "texture: " + as::toString(testAssetGuid("textures/leaf_base.png")) + "\n"
      "filter: linear\naddress_mode: repeat\n"
      "base_color_factor: 1 1 1 1\nmetallic_factor: 1\nroughness_factor: 1\n"
      "metallic_roughness_map_asset: " + as::toString(testAssetGuid("texture_sample/source.png")) + "\n");
  const auto managedScene =
      cookFixtureSceneWithMaterials(dir.path, {"meshes/quad.mesh.txt"}, {"materials/bad_managed.material.txt"});
  const fs::path managedBadCatalog = writeCatalog(
      {makeRec(as::CatalogAssetType::Scene, as::CatalogRoot::Assets, "scene", managedScene.artifactPath,
               managedScene.metadataPath, as::kSceneArtifactSchemaVersion, std::nullopt,
               {testAssetGuid("meshes/quad.mesh.txt"), testAssetGuid("materials/bad_managed.material.txt")}),
       makeRec(as::CatalogAssetType::Mesh, as::CatalogRoot::Assets, "meshes/quad.mesh.txt", mesh.artifactPath,
               mesh.metadataPath, as::kMeshArtifactSchemaVersion, std::nullopt, {}),
       makeRec(as::CatalogAssetType::Material, as::CatalogRoot::Assets, "materials/bad_managed.material.txt",
               managedBadMat.artifactPath, managedBadMat.metadataPath, as::kMappedMaterialArtifactSchemaVersion, 11u,
               {testAssetGuid("textures/leaf_base.png"), testAssetGuid("texture_sample/source.png")}),
       makeRec(as::CatalogAssetType::Texture, as::CatalogRoot::Assets, "textures/leaf_base.png", baseTex.artifactPath,
               baseTex.metadataPath, as::kTextureArtifactSchemaVersion, std::nullopt, {}),
       makeRec(as::CatalogAssetType::Texture, as::CatalogRoot::Content, "texture_sample/source.png",
               managedWrongTex.artifactPath, managedWrongTex.metadataPath, as::kTextureArtifactSchemaVersion,
               std::nullopt, {})},
      "managed_bad_catalog.txt");
  const auto managedResult =
      loadAndBakeScene(makeSceneConfig(managedBadCatalog), device.get(), meshArtifactPositionLayout());
  REQUIRE(managedResult.isErr());
  CHECK(managedResult.error() == RuntimeInitError::SceneDependencyLoadFailed);
  REQUIRE(device->waitIdle().isOk());
}

TEST_CASE("Spec 0288: shared ARM uploads once, MR-only IBL binds neutral white AO, and Forward + Deferred run clean under Fatal VVL",
          "[runtime][gpu][material_realization][spec0288]") {
  namespace as = atlantis::asset_system;
  // Part A: Direct realizePendingMaterials() invariants (single upload for shared ARM + neutral AO for MR-only IBL).
  {
    auto deviceResult = atlantis::vulkan_backend::createDevice(
        {.applicationName = "Atlantis Spec 0288 Material Realization GPU Tests", .enableValidationLayers = true});
    REQUIRE(deviceResult.isOk());
    std::unique_ptr<atlantis::rhi::Device> device = std::move(deviceResult.value());

    auto offscreenResult = device->createOffscreenTarget({.extent = Extent2D{64, 64}, .format = Format::Rgba8Unorm});
    REQUIRE(offscreenResult.isOk());
    auto offscreenTarget = std::move(offscreenResult.value());

    const auto pbrIblVert = loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR) + "/pbr_ibl.vert.spv");
    const auto pbrIblFrag = loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR) + "/pbr_ibl.frag.spv");
    const auto pbrIblOccPackedFrag =
        loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR) + "/pbr_ibl_occlusion_packed.frag.spv");
    auto pbrIblRefl = loadReflectionMetadata(std::string(ATLANTIS_RUNTIME_PBR_IBL_SHADER_DIR) + "/pbr_ibl.vert.refl.json");
    REQUIRE(pbrIblVert.has_value());
    REQUIRE(pbrIblFrag.has_value());
    REQUIRE(pbrIblOccPackedFrag.has_value());
    REQUIRE(pbrIblRefl.isOk());
    const auto pbrIblLayout = pbrDirectLitVertexLayout(pbrIblRefl.value());
    REQUIRE(pbrIblLayout.has_value());

    const auto pbrIblNorVert =
        loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map.vert.spv");
    const auto pbrIblNorFrag =
        loadSpirvFile(std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map.frag.spv");
    const auto pbrIblNorOccPackedFrag = loadSpirvFile(
        std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map_occlusion_packed.frag.spv");
    auto pbrIblNorRefl = loadReflectionMetadata(
        std::string(ATLANTIS_RUNTIME_PBR_IBL_NORMAL_MAP_SHADER_DIR) + "/pbr_ibl_normal_map.vert.refl.json");
    REQUIRE(pbrIblNorVert.has_value());
    REQUIRE(pbrIblNorFrag.has_value());
    REQUIRE(pbrIblNorOccPackedFrag.has_value());
    REQUIRE(pbrIblNorRefl.isOk());
    const auto pbrIblNorLayout = pbrDirectLitNormalMapVertexLayout(pbrIblNorRefl.value());
    REQUIRE(pbrIblNorLayout.has_value());

    std::unique_ptr<atlantis::rhi::SampledTexture> defaultEmissive;
    {
      auto cmdRes = device->createCommandList();
      REQUIRE(cmdRes.isOk());
      auto defRes = atlantis::runtime::createDefaultEmissiveTexture(*device, *cmdRes.value());
      REQUIRE(defRes.isOk());
      defaultEmissive = std::move(defRes.value().texture);
      auto targetRes = offscreenTarget->acquireTarget();
      REQUIRE(targetRes.isOk());
      REQUIRE(device->submit(std::move(cmdRes.value()), *targetRes.value()).isOk());
      REQUIRE(device->waitIdle().isOk());
    }

    constexpr AssetId kBaseId = 0x28801ULL;
    constexpr AssetId kNormalId = 0x28802ULL;
    constexpr AssetId kArmId = 0x28803ULL;
    constexpr AssetId kMrOnlyId = 0x28804ULL;
    constexpr AssetId kMatFoliage = 0x28811ULL;
    constexpr AssetId kMatMrOnly = 0x28812ULL;

    const auto makeTex = [](TextureColorSpace cs, std::array<std::uint8_t, 4> px) {
      TextureAssetData t;
      t.width = 2;
      t.height = 2;
      t.colorSpace = cs;
      t.pixelBytes.resize(16);
      for (std::size_t i = 0; i < 16; i += 4)
        for (std::size_t c = 0; c < 4; ++c) t.pixelBytes[i + c] = px[c];
      return t;
    };
    std::unordered_map<AssetId, TextureAssetData> textureDataMap{
        {kBaseId, makeTex(TextureColorSpace::Srgb, {140, 180, 90, 255})},
        {kNormalId, makeTex(TextureColorSpace::Unorm, {128, 128, 255, 255})},
        {kArmId, makeTex(TextureColorSpace::Unorm, {200, 150, 0, 255})},
        {kMrOnlyId, makeTex(TextureColorSpace::Unorm, {255, 90, 240, 255})},
    };

    MaterialAssetData foliage;
    foliage.kind = MaterialKind::PbrDirectLit;
    foliage.textureAsset = kBaseId;
    foliage.normalMapTexture = kNormalId;
    foliage.metallicRoughnessMap = kArmId;
    foliage.occlusionMap = kArmId;  // shared packed ARM
    foliage.alphaMode = as::MaterialAlphaMode::Mask;
    foliage.alphaCutoff = 0.45f;
    foliage.mirrorBackfaceNormal = as::MirrorBackfaceSwitch::On;

    MaterialAssetData mrOnly;
    mrOnly.kind = MaterialKind::PbrDirectLit;
    mrOnly.textureAsset = kBaseId;
    mrOnly.normalMapTexture = kNormalId;
    mrOnly.metallicRoughnessMap = kMrOnlyId;  // no occlusionMap -> neutral white AO fallback under IBL

    std::unordered_map<AssetId, MaterialAssetData> materialDataMap{
        {kMatFoliage, foliage},
        {kMatMrOnly, mrOnly},
    };
    std::unordered_map<AssetId, std::unique_ptr<atlantis::rhi::SampledTexture>> sampledTextures;

    auto cmdRes = device->createCommandList();
    REQUIRE(cmdRes.isOk());
    auto realized = realizePendingMaterials(
        *device, *cmdRes.value(), *pbrIblLayout, *pbrIblVert, *pbrIblFrag, *pbrIblLayout, *pbrIblVert,
        *pbrIblFrag, *pbrIblLayout, *pbrIblVert, *pbrIblFrag, *pbrIblLayout, *pbrIblVert, *pbrIblFrag,
        *pbrIblNorLayout, *pbrIblNorVert, *pbrIblNorFrag, *pbrIblNorLayout, *pbrIblNorVert,
        *pbrIblNorFrag, *pbrIblLayout, *pbrIblVert, *pbrIblFrag, *pbrIblNorLayout, *pbrIblNorVert,
        *pbrIblNorFrag, *pbrIblLayout, *pbrIblVert, *pbrIblFrag, *pbrIblNorLayout, *pbrIblNorVert,
        *pbrIblNorFrag, *pbrIblLayout, *pbrIblVert, *pbrIblFrag, *pbrIblNorLayout, *pbrIblNorVert,
        *pbrIblNorFrag, /*environmentEnabled=*/true, {kMatFoliage, kMatMrOnly}, sampledTextures, materialDataMap,
        textureDataMap, *defaultEmissive, {}, {}, {}, *pbrIblOccPackedFrag, {}, *pbrIblNorOccPackedFrag);

    REQUIRE(realized.size() == 2);
    const auto& foliageCand = realized.at(kMatFoliage);
    REQUIRE(foliageCand.material != nullptr);
    CHECK(foliageCand.newPackedTexture != nullptr);
    CHECK(foliageCand.newOcclusionTexture == nullptr);  // shared ARM uploaded only once
    CHECK(foliageCand.material->metallicRoughnessMap() == foliageCand.newPackedTexture.get());
    CHECK(foliageCand.material->occlusionMap() == foliageCand.newPackedTexture.get());
    CHECK(foliageCand.material->alphaMode() == atlantis::renderer::MaterialAlphaMode::Mask);
    CHECK(foliageCand.material->mirrorBackfaceNormal());
    CHECK(foliageCand.material->environmentBinding() == atlantis::renderer::MaterialEnvironmentBinding::Ibl);

    const auto& mrCand = realized.at(kMatMrOnly);
    REQUIRE(mrCand.material != nullptr);
    CHECK(mrCand.newPackedTexture != nullptr);
    CHECK(mrCand.newOcclusionTexture == nullptr);
    CHECK(mrCand.material->environmentBinding() == atlantis::renderer::MaterialEnvironmentBinding::Ibl);
    CHECK(mrCand.material->metallicRoughnessMap() == mrCand.newPackedTexture.get());
    CHECK(mrCand.material->occlusionMap() == defaultEmissive.get());  // neutral 1x1 white AO fallback

    auto targetRes = offscreenTarget->acquireTarget();
    REQUIRE(targetRes.isOk());
    REQUIRE(device->submit(std::move(cmdRes.value()), *targetRes.value()).isOk());
    REQUIRE(device->waitIdle().isOk());
  }
}

namespace {

void runSpec0288RuntimeE2e(atlantis::runtime::RenderPath pathMode, atlantis::runtime::DiffuseGiMode giMode) {
  namespace as = atlantis::asset_system;
  TempDirGuard dir(pathMode == atlantis::runtime::RenderPath::Deferred ? "spec0288_e2e_deferred"
                                                                       : "spec0288_e2e_forward");
  const CookedMeshFixture mesh = cookFixtureMesh(dir.path, "meshes/tri.mesh.txt");
  const auto cookTex = [&](const std::string& logicalPath, as::TextureColorSpace cs,
                           std::array<std::uint8_t, 4> rgba) {
    constexpr std::uint32_t kExtent = 4;
    std::vector<std::uint8_t> pixels(kExtent * kExtent * 4);
    for (std::size_t i = 0; i < pixels.size(); i += 4)
      for (std::size_t c = 0; c < 4; ++c) pixels[i + c] = rgba[c];
    const fs::path artifactPath = dir.path / (logicalPath + ".atex");
    const fs::path metadataPath = dir.path / (logicalPath + ".atex.meta.txt");
    REQUIRE(cookTexture(pixels.data(), kExtent, kExtent, 4, cs, logicalPath, testAssetGuid(logicalPath), artifactPath,
                        metadataPath)
                .isOk());
    return CookedTextureFixture{artifactPath, metadataPath};
  };
  const auto baseTex = cookTex("textures/base.png", as::TextureColorSpace::Srgb, {180, 160, 140, 255});
  const auto norTex = cookTex("textures/nor.png", as::TextureColorSpace::Unorm, {128, 128, 255, 255});
  const auto armTex = cookTex("textures/arm.png", as::TextureColorSpace::Unorm, {200, 130, 20, 255});

  const auto cookMat = [&](const std::string& logicalPath, const std::string& text) {
    const fs::path src = dir.path / "src" / (logicalPath + ".txt");
    writeFile(src, text);
    const fs::path art = dir.path / (logicalPath + ".amaterial");
    const fs::path meta = dir.path / (logicalPath + ".amaterial.meta.txt");
    REQUIRE(cookMaterial(src.string(), logicalPath, testAssetGuid(logicalPath), art.string(), meta.string()).isOk());
    return CookedMaterialFixture{art, meta};
  };
  const auto matArmOpaque = cookMat(
      "materials/arm_opaque.material.txt",
      "atlantis_material_source_version: 13\nkind: pbr_direct_lit\n"
      "texture: " + as::toString(testAssetGuid("textures/base.png")) + "\n"
      "filter: linear\naddress_mode: repeat\nbase_color_factor: 1 1 1 1\nmetallic_factor: 1\nroughness_factor: 1\n"
      "normal_map: " + as::toString(testAssetGuid("textures/nor.png")) + "\n"
      "metallic_roughness_map_asset: " + as::toString(testAssetGuid("textures/arm.png")) + "\n"
      "occlusion_map_asset: " + as::toString(testAssetGuid("textures/arm.png")) + "\n");
  const auto matMrOnly = cookMat(
      "materials/mr_only.material.txt",
      "atlantis_material_source_version: 11\nkind: pbr_direct_lit\n"
      "texture: " + as::toString(testAssetGuid("textures/base.png")) + "\n"
      "filter: linear\naddress_mode: repeat\nbase_color_factor: 1 1 1 1\nmetallic_factor: 1\nroughness_factor: 1\n"
      "normal_map: " + as::toString(testAssetGuid("textures/nor.png")) + "\n"
      "metallic_roughness_map_asset: " + as::toString(testAssetGuid("textures/arm.png")) + "\n");
  const auto matFoliageV15 = cookMat(
      "materials/foliage_v15.material.txt",
      "atlantis_material_source_version: 15\nkind: pbr_direct_lit\n"
      "texture: " + as::toString(testAssetGuid("textures/base.png")) + "\n"
      "filter: linear\naddress_mode: repeat\nbase_color_factor: 1 1 1 1\nmetallic_factor: 1\nroughness_factor: 1\n"
      "alpha_mode: mask\nalpha_cutoff: 0.45\n"
      "normal_map: " + as::toString(testAssetGuid("textures/nor.png")) + "\n"
      "metallic_roughness_map_asset: " + as::toString(testAssetGuid("textures/arm.png")) + "\n"
      "occlusion_map_asset: " + as::toString(testAssetGuid("textures/arm.png")) + "\n"
      "backface_normal: mirror\n");

  const std::string sceneSrc =
      "atlantis_scene_source_version: 7\nnode_count: 5\nactive_camera: 1\n"
      "node: node_id=1" + testNodeGuidToken(1) +
      " parent=none position=0.0 0.5 3.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 "
      "camera_fov_y=1.0472 camera_near_z=0.1 camera_far_z=100.0\n"
      "node: node_id=2" + testNodeGuidToken(2) +
      " parent=none position=-1.2 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=" +
      as::toString(testAssetGuid("meshes/tri.mesh.txt")) + " material=" +
      as::toString(testAssetGuid("materials/arm_opaque.material.txt")) + "\n"
      "node: node_id=3" + testNodeGuidToken(3) +
      " parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=" +
      as::toString(testAssetGuid("meshes/tri.mesh.txt")) + " material=" +
      as::toString(testAssetGuid("materials/mr_only.material.txt")) + "\n"
      "node: node_id=4" + testNodeGuidToken(4) +
      " parent=none position=1.2 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=" +
      as::toString(testAssetGuid("meshes/tri.mesh.txt")) + " material=" +
      as::toString(testAssetGuid("materials/foliage_v15.material.txt")) + "\n"
      "node: node_id=5" + testNodeGuidToken(5) +
      " parent=none position=0.0 0.0 0.0 rotation=0.5 -0.6 0.0 scale=1.0 1.0 1.0 "
      "light=directional color=1.0 0.95 0.9 intensity=2.0\n";
  const fs::path sceneSrcPath = dir.path / "e2e.scene.txt";
  writeFile(sceneSrcPath, sceneSrc);
  const fs::path sceneArt = dir.path / "e2e.ascene";
  const fs::path sceneMeta = dir.path / "e2e.ascene.meta.txt";
  REQUIRE(cookScene(sceneSrcPath.string(), testAssetGuid("scene"), sceneArt.string(), sceneMeta.string()).isOk());

  const auto makeRec = [&](as::CatalogAssetType type, const std::string& logicalPath, const fs::path& artifact,
                           const fs::path& meta, std::uint32_t artSchema, std::optional<std::uint32_t> srcSchema,
                           std::vector<as::AssetGuid> deps) {
    as::AssetCatalogRecord r;
    r.guid = testAssetGuid(logicalPath);
    r.assetId = as::assetKey(r.guid);
    r.type = type;
    r.source = {as::CatalogRoot::Assets, logicalPath, ""};
    r.artifact = fs::relative(artifact, dir.path).generic_string();
    r.metadata = fs::relative(meta, dir.path).generic_string();
    r.artifactSchema = artSchema;
    r.sourceSchema = srcSchema;
    r.tool = "test";
    r.dependencies = std::move(deps);
    return r;
  };
  const fs::path catalogPath = dir.path / "catalog.txt";
  writeFile(catalogPath, as::serializeAssetCatalog({
      makeRec(as::CatalogAssetType::Scene, "scene", sceneArt, sceneMeta, as::kSceneArtifactSchemaVersion, std::nullopt,
              {testAssetGuid("meshes/tri.mesh.txt"), testAssetGuid("materials/arm_opaque.material.txt"),
               testAssetGuid("materials/mr_only.material.txt"), testAssetGuid("materials/foliage_v15.material.txt")}),
      makeRec(as::CatalogAssetType::Mesh, "meshes/tri.mesh.txt", mesh.artifactPath, mesh.metadataPath,
              as::kMeshArtifactSchemaVersion, std::nullopt, {}),
      makeRec(as::CatalogAssetType::Material, "materials/arm_opaque.material.txt", matArmOpaque.artifactPath,
              matArmOpaque.metadataPath, as::kCombinedMaterialArtifactSchemaVersion,
              as::kCombinedMaterialSourceSchemaVersion,
              {testAssetGuid("textures/base.png"), testAssetGuid("textures/nor.png"),
               testAssetGuid("textures/arm.png")}),
      makeRec(as::CatalogAssetType::Material, "materials/mr_only.material.txt", matMrOnly.artifactPath,
              matMrOnly.metadataPath, as::kMappedMaterialArtifactSchemaVersion, 11u,
              {testAssetGuid("textures/base.png"), testAssetGuid("textures/nor.png"),
               testAssetGuid("textures/arm.png")}),
      makeRec(as::CatalogAssetType::Material, "materials/foliage_v15.material.txt", matFoliageV15.artifactPath,
              matFoliageV15.metadataPath, as::kMappedMirrorMaterialArtifactSchemaVersion,
              as::kMappedMirrorMaterialSourceSchemaVersion,
              {testAssetGuid("textures/base.png"), testAssetGuid("textures/nor.png"),
               testAssetGuid("textures/arm.png")}),
      makeRec(as::CatalogAssetType::Texture, "textures/base.png", baseTex.artifactPath, baseTex.metadataPath,
              as::kTextureArtifactSchemaVersion, std::nullopt, {}),
      makeRec(as::CatalogAssetType::Texture, "textures/nor.png", norTex.artifactPath, norTex.metadataPath,
              as::kTextureArtifactSchemaVersion, std::nullopt, {}),
      makeRec(as::CatalogAssetType::Texture, "textures/arm.png", armTex.artifactPath, armTex.metadataPath,
              as::kTextureArtifactSchemaVersion, std::nullopt, {}),
  }));

  BootstrapConfig cfg;
  cfg.applicationName = "Spec 0288 E2E";
  cfg.shaderManifestPath = ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH;
  cfg.assetArtifactPath = ATLANTIS_RUNTIME_ASSET_ARTIFACT_PATH;
  cfg.assetMetadataPath = ATLANTIS_RUNTIME_ASSET_METADATA_PATH;
  cfg.assetCatalogPath = catalogPath.string();
  cfg.sceneAsset = testAssetGuid("scene");
  cfg.environmentArtifactPath = ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH;
  cfg.environmentMetadataPath = ATLANTIS_RUNTIME_ENVIRONMENT_METADATA_PATH;
  cfg.renderPath = pathMode;
  cfg.diffuseGiMode = giMode;
  cfg.enableValidationLayers = true;
  cfg.requestedClientWidth = 320;
  cfg.requestedClientHeight = 180;
  auto appResult = atlantis::runtime::createRuntimeApplication(cfg);
  REQUIRE(appResult.isOk());
  auto app = std::move(appResult.value());
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(app.shutdown() == atlantis::runtime::RuntimeExitReason::Success);
}

}  // namespace

TEST_CASE("Spec 0288: Forward IBL renders shared ARM, MR-only neutral AO, and v15 masked foliage cleanly under Fatal VVL",
          "[runtime][gpu][material_realization][spec0288_forward]") {
  runSpec0288RuntimeE2e(atlantis::runtime::RenderPath::Forward, atlantis::runtime::DiffuseGiMode::Legacy);
}

TEST_CASE("Spec 0288: Deferred + ProbeHybrid renders shared ARM, MR-only neutral AO, and v15 masked foliage cleanly under Fatal VVL",
          "[runtime][gpu][material_realization][spec0288_deferred]") {
  runSpec0288RuntimeE2e(atlantis::runtime::RenderPath::Deferred, atlantis::runtime::DiffuseGiMode::ProbeHybrid);
}

namespace {

void runSpec0320TerrainSplatRuntimeE2e(atlantis::runtime::RenderPath pathMode, atlantis::runtime::DiffuseGiMode giMode) {
  namespace as = atlantis::asset_system;
  TempDirGuard dir(pathMode == atlantis::runtime::RenderPath::Deferred ? "spec0320_terrain_e2e_deferred"
                                                                       : "spec0320_terrain_e2e_forward");
  const CookedMeshFixture mesh = cookFixtureMesh(dir.path, "meshes/terrain.mesh.txt");
  const auto cookTex = [&](const std::string& logicalPath, as::TextureColorSpace cs,
                           std::array<std::uint8_t, 4> rgba) {
    constexpr std::uint32_t kExtent = 8;
    std::vector<std::uint8_t> pixels(kExtent * kExtent * 4);
    for (std::size_t i = 0; i < pixels.size(); i += 4)
      for (std::size_t c = 0; c < 4; ++c) pixels[i + c] = rgba[c];
    const fs::path artifactPath = dir.path / (logicalPath + ".atex");
    const fs::path metadataPath = dir.path / (logicalPath + ".atex.meta.txt");
    REQUIRE(cookTexture(pixels.data(), kExtent, kExtent, 4, cs, logicalPath, testAssetGuid(logicalPath), artifactPath,
                        metadataPath)
                .isOk());
    return CookedTextureFixture{artifactPath, metadataPath};
  };
  const auto splatTex = cookTex("textures/splat_unorm.png", as::TextureColorSpace::Unorm, {200, 55, 0, 0});
  const auto macroTex = cookTex("textures/macro_srgb.png", as::TextureColorSpace::Srgb, {188, 188, 188, 255});
  const auto albedoAtlas = cookTex("textures/albedo_height_srgb.png", as::TextureColorSpace::Srgb, {140, 150, 110, 180});
  const auto normalAtlas = cookTex("textures/normal_unorm.png", as::TextureColorSpace::Unorm, {128, 128, 255, 255});
  const auto armAtlas = cookTex("textures/arm_unorm.png", as::TextureColorSpace::Unorm, {220, 210, 0, 255});

  const fs::path matSrc = dir.path / "src/terrain.material.txt";
  writeFile(matSrc,
            "atlantis_material_source_version: 16\nkind: pbr_terrain_splat\n"
            "texture: " + as::toString(testAssetGuid("textures/splat_unorm.png")) + "\n"
            "filter: linear\naddress_mode: clamp_to_edge\nbase_color_factor: 1 1 1 1\n"
            "metallic_factor: 0\nroughness_factor: 1\n"
            "macro_tint_map: " + as::toString(testAssetGuid("textures/macro_srgb.png")) + "\n"
            "layer_albedo_height_atlas: " + as::toString(testAssetGuid("textures/albedo_height_srgb.png")) + "\n"
            "layer_normal_atlas: " + as::toString(testAssetGuid("textures/normal_unorm.png")) + "\n"
            "layer_arm_atlas: " + as::toString(testAssetGuid("textures/arm_unorm.png")) + "\n"
            "layer_tiling: 0.15 0.2 0.25 0.18\nheight_contrast: 0.14\nmacro_strength: 1\n"
            "normal_strength: 1\ntiling_space: world_xz\n");
  const fs::path matArt = dir.path / "materials/terrain.amaterial";
  const fs::path matMeta = dir.path / "materials/terrain.amaterial.meta.txt";
  REQUIRE(cookMaterial(matSrc.string(), "materials/terrain.material.txt",
                       testAssetGuid("materials/terrain.material.txt"), matArt.string(), matMeta.string())
              .isOk());

  const std::string sceneSrc =
      "atlantis_scene_source_version: 7\nnode_count: 3\nactive_camera: 1\n"
      "node: node_id=1" + testNodeGuidToken(1) +
      " parent=none position=0.0 0.5 3.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 "
      "camera_fov_y=1.0472 camera_near_z=0.1 camera_far_z=100.0\n"
      "node: node_id=2" + testNodeGuidToken(2) +
      " parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=" +
      as::toString(testAssetGuid("meshes/terrain.mesh.txt")) + " material=" +
      as::toString(testAssetGuid("materials/terrain.material.txt")) + "\n"
      "node: node_id=3" + testNodeGuidToken(3) +
      " parent=none position=0.0 0.0 0.0 rotation=0.5 -0.6 0.0 scale=1.0 1.0 1.0 "
      "light=directional color=1.0 0.95 0.9 intensity=2.0\n";
  const fs::path sceneSrcPath = dir.path / "terrain_e2e.scene.txt";
  writeFile(sceneSrcPath, sceneSrc);
  const fs::path sceneArt = dir.path / "terrain_e2e.ascene";
  const fs::path sceneMeta = dir.path / "terrain_e2e.ascene.meta.txt";
  REQUIRE(cookScene(sceneSrcPath.string(), testAssetGuid("scene"), sceneArt.string(), sceneMeta.string()).isOk());

  const auto makeRec = [&](as::CatalogAssetType type, const std::string& logicalPath, const fs::path& artifact,
                           const fs::path& meta, std::uint32_t artSchema, std::optional<std::uint32_t> srcSchema,
                           std::vector<as::AssetGuid> deps) {
    as::AssetCatalogRecord r;
    r.guid = testAssetGuid(logicalPath);
    r.assetId = as::assetKey(r.guid);
    r.type = type;
    r.source = {as::CatalogRoot::Assets, logicalPath, ""};
    r.artifact = fs::relative(artifact, dir.path).generic_string();
    r.metadata = fs::relative(meta, dir.path).generic_string();
    r.artifactSchema = artSchema;
    r.sourceSchema = srcSchema;
    r.tool = "test";
    r.dependencies = std::move(deps);
    return r;
  };
  const fs::path catalogPath = dir.path / "catalog.txt";
  writeFile(catalogPath, as::serializeAssetCatalog({
      makeRec(as::CatalogAssetType::Scene, "scene", sceneArt, sceneMeta, as::kSceneArtifactSchemaVersion, std::nullopt,
              {testAssetGuid("meshes/terrain.mesh.txt"), testAssetGuid("materials/terrain.material.txt")}),
      makeRec(as::CatalogAssetType::Mesh, "meshes/terrain.mesh.txt", mesh.artifactPath, mesh.metadataPath,
              as::kMeshArtifactSchemaVersion, std::nullopt, {}),
      makeRec(as::CatalogAssetType::Material, "materials/terrain.material.txt", matArt, matMeta,
              as::kTerrainSplatMaterialArtifactSchemaVersion, as::kTerrainSplatMaterialSourceSchemaVersion,
              {testAssetGuid("textures/splat_unorm.png"), testAssetGuid("textures/macro_srgb.png"),
               testAssetGuid("textures/albedo_height_srgb.png"), testAssetGuid("textures/normal_unorm.png"),
               testAssetGuid("textures/arm_unorm.png")}),
      makeRec(as::CatalogAssetType::Texture, "textures/splat_unorm.png", splatTex.artifactPath, splatTex.metadataPath,
              as::kTextureArtifactSchemaVersion, std::nullopt, {}),
      makeRec(as::CatalogAssetType::Texture, "textures/macro_srgb.png", macroTex.artifactPath, macroTex.metadataPath,
              as::kTextureArtifactSchemaVersion, std::nullopt, {}),
      makeRec(as::CatalogAssetType::Texture, "textures/albedo_height_srgb.png", albedoAtlas.artifactPath,
              albedoAtlas.metadataPath, as::kTextureArtifactSchemaVersion, std::nullopt, {}),
      makeRec(as::CatalogAssetType::Texture, "textures/normal_unorm.png", normalAtlas.artifactPath,
              normalAtlas.metadataPath, as::kTextureArtifactSchemaVersion, std::nullopt, {}),
      makeRec(as::CatalogAssetType::Texture, "textures/arm_unorm.png", armAtlas.artifactPath, armAtlas.metadataPath,
              as::kTextureArtifactSchemaVersion, std::nullopt, {}),
  }));

  BootstrapConfig cfg;
  cfg.applicationName = "Spec 0320 Terrain Splat E2E";
  cfg.shaderManifestPath = ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH;
  cfg.assetArtifactPath = ATLANTIS_RUNTIME_ASSET_ARTIFACT_PATH;
  cfg.assetMetadataPath = ATLANTIS_RUNTIME_ASSET_METADATA_PATH;
  cfg.assetCatalogPath = catalogPath.string();
  cfg.sceneAsset = testAssetGuid("scene");
  cfg.environmentArtifactPath = ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH;
  cfg.environmentMetadataPath = ATLANTIS_RUNTIME_ENVIRONMENT_METADATA_PATH;
  cfg.renderPath = pathMode;
  cfg.diffuseGiMode = giMode;
  cfg.enableValidationLayers = true;
  cfg.requestedClientWidth = 320;
  cfg.requestedClientHeight = 180;
  auto appResult = atlantis::runtime::createRuntimeApplication(cfg);
  REQUIRE(appResult.isOk());
  auto app = std::move(appResult.value());
  app.runFrame();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  REQUIRE(app.shutdown() == atlantis::runtime::RuntimeExitReason::Success);
}

}  // namespace

TEST_CASE("Spec 0320: Forward IBL loads and renders cooked v16 pbr_terrain_splat through AssetCatalog under Fatal VVL",
          "[runtime][gpu][material_realization][spec0320_forward]") {
  runSpec0320TerrainSplatRuntimeE2e(atlantis::runtime::RenderPath::Forward, atlantis::runtime::DiffuseGiMode::Legacy);
}

TEST_CASE("Spec 0320: Deferred + ProbeHybrid loads and renders cooked v16 pbr_terrain_splat through AssetCatalog under Fatal VVL",
          "[runtime][gpu][material_realization][spec0320_deferred]") {
  runSpec0320TerrainSplatRuntimeE2e(atlantis::runtime::RenderPath::Deferred, atlantis::runtime::DiffuseGiMode::ProbeHybrid);
}
