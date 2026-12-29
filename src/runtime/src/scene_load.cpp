#include <atlantis/profile.h>
#include <atlantis/runtime/scene_load.h>

#include <atlantis/assert.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/decode_scene.h>
#include <atlantis/asset_system/load.h>
#include <atlantis/asset_system/load_material.h>
#include <atlantis/asset_system/load_texture.h>
#include <atlantis/asset_system/material_artifact.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/scene_artifact.h>
#include <atlantis/asset_system/environment_artifact.h>
#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/log.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/world/scene_instantiation.h>

#include "diffuse_gi_voxelizer.h"
#include "scene_picking.h"

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <string>
#include <utility>
#include <vector>

namespace atlantis::runtime {

namespace {

using atlantis::asset_system::AssetCatalog;
using atlantis::asset_system::AssetCatalogRecord;
using atlantis::asset_system::CatalogAssetType;

// The artifact schemas this Runtime's loaders accept, per asset type (Plan
// 0047 P14): the catalog records each artifact's schema so a mismatch is
// reported before any artifact file is opened.
[[nodiscard]] bool isSupportedArtifactSchema(CatalogAssetType type, std::uint32_t schema) noexcept {
  switch (type) {
    case CatalogAssetType::Mesh:
      return schema == atlantis::asset_system::kMeshArtifactSchemaVersion ||
             schema == atlantis::asset_system::kMeshArtifactSchemaVersionU32;
    case CatalogAssetType::Texture:
      return schema == atlantis::asset_system::kTextureArtifactSchemaVersion ||
             schema == atlantis::asset_system::kLookLutTextureArtifactSchemaVersion ||
             schema == atlantis::asset_system::kAstc4x4TextureArtifactSchemaVersion ||
             schema == atlantis::asset_system::kArrayTextureArtifactSchemaVersion;
    case CatalogAssetType::Material:
      return schema == atlantis::asset_system::kMaterialArtifactSchemaVersion ||
             schema == atlantis::asset_system::kMappedMaterialArtifactSchemaVersion ||
             schema == atlantis::asset_system::kOcclusionMaterialArtifactSchemaVersion ||
             schema == atlantis::asset_system::kCombinedMaterialArtifactSchemaVersion ||
             schema == atlantis::asset_system::kMirrorMaterialArtifactSchemaVersion ||
             schema == atlantis::asset_system::kMappedMirrorMaterialArtifactSchemaVersion ||
             schema == atlantis::asset_system::kTerrainSplatMaterialArtifactSchemaVersion ||
             schema == atlantis::asset_system::kTerrainSplatArrayMaterialArtifactSchemaVersion;
    case CatalogAssetType::Scene:
      return schema == atlantis::asset_system::kSceneArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneEnvironmentArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneLocalShadowArtifactSchemaVersion ||
             schema == atlantis::asset_system::kScenePlanarReflectionArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneShadowGradeArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneShadowDepthOffsetArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneAmbientOcclusionArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneTemporalAntialiasingArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneScreenSpaceDiffuseGiArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneLookLutArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneDepthOfFieldArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneShadowCoverageArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneBlackSkyArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneShadowPcfArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneLensArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneAmbientOcclusionParamsArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneShadowCascadesArtifactSchemaVersion ||
             schema == atlantis::asset_system::kSceneAreaLightEmissiveArtifactSchemaVersion;
    case CatalogAssetType::Environment:
      return schema == atlantis::asset_system::kEnvironmentArtifactSchemaVersion;
    case CatalogAssetType::Vfx:
      return schema == atlantis::asset_system::kVfxArtifactSchemaVersionV1 ||
             schema == atlantis::asset_system::kVfxArtifactSchemaVersion;
    case CatalogAssetType::GltfImport:
      return false;
  }
  return false;
}

// Resolves `id` to its catalog record and checks it is `expected` with a
// supported artifact schema. Pure lookup, no I/O.
[[nodiscard]] atlantis::Result<const AssetCatalogRecord*, RuntimeInitError> resolveDependency(
    const AssetCatalog& catalog, atlantis::asset_system::AssetId id, CatalogAssetType expected) {
  using ResultT = atlantis::Result<const AssetCatalogRecord*, RuntimeInitError>;
  const AssetCatalogRecord* record = catalog.find(id);
  if (record == nullptr) {
    ATLANTIS_LOG_ERROR("scene references an AssetId with no catalog record");
    return ResultT::Err(RuntimeInitError::SceneDependencyUnresolved);
  }
  if (record->type != expected) {
    ATLANTIS_LOG_ERROR("a catalog record is not the asset type its referrer needs");
    return ResultT::Err(RuntimeInitError::DependencyTypeMismatch);
  }
  if (!isSupportedArtifactSchema(record->type, record->artifactSchema)) {
    ATLANTIS_LOG_ERROR("a catalog record's artifact schema is not supported by this Runtime");
    return ResultT::Err(RuntimeInitError::UnsupportedArtifactSchema);
  }
  return ResultT::Ok(record);
}

// Plan 0051 P5: steps (a)-(e) -- the decoded scene and its loaded
// dependencies, before any World exists.
struct LoadedScene {
  atlantis::asset_system::ValidatedSceneData scene;
  std::optional<PlanarSurface> planarSurface;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::renderer::Mesh> meshResourceMap;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData> materialDataMap;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData> textureDataMap;
  std::unordered_map<atlantis::asset_system::AssetId, PickMeshGeometry> pickGeometry;  // Plan 0062 P5
};

// Plan 0065 P4: steps (c)-(e) over a decoded scene -- what it references,
// and everything of that `loaded` lacks, loaded. With no `loaded` (the
// startup path) every reference is loaded, exactly as before the split.
struct LoadedDependencies {
  std::optional<PlanarSurface> planarSurface;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::renderer::Mesh> meshResourceMap;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData> materialDataMap;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData> textureDataMap;
  std::unordered_map<atlantis::asset_system::AssetId, PickMeshGeometry> pickGeometry;
  std::vector<atlantis::asset_system::AssetId> meshIds;      // every mesh the scene references
  std::vector<atlantis::asset_system::AssetId> materialIds;  // every material it references
  std::vector<atlantis::asset_system::AssetId> textureIds;   // every texture those materials reference
};

[[nodiscard]] atlantis::Result<LoadedDependencies, RuntimeInitError> loadDependencies(
    const AssetCatalog& catalog, const atlantis::asset_system::ValidatedSceneData& scene,
    const LoadedSceneResources* loaded, atlantis::rhi::Device* device,
    const atlantis::rhi::VertexInputLayout& vertexInputLayout, bool retainPickGeometry) {
  using ResultT = atlantis::Result<LoadedDependencies, RuntimeInitError>;
  using atlantis::renderer::createMesh;
  const auto meshLoaded = [&](atlantis::asset_system::AssetId id) { return loaded && loaded->meshes.contains(id); };
  const auto materialLoaded = [&](atlantis::asset_system::AssetId id) {
    return loaded && loaded->materials.contains(id);
  };

  // (c) Collect distinct mesh AND material AssetIds, each in its own
  // ascending FIRST-REFERENCE order -- the sole source of this Plan's
  // own load-order guarantee (Spec 0015 Human Review Approval item 10),
  // widened by Plan 0018 Section P11 to a second, independent
  // distinct-id collection for materials. Walks the scene's own node
  // array in index order; the resolver (built in (a), AssetId-sorted
  // for lookup only) is never iterated here or anywhere else. Texture
  // AssetIds are NOT collected here -- a material's own texture
  // reference is only known once that material has itself already
  // loaded (step (e) below), since it lives inside the material's own
  // artifact, not the scene's.
  std::vector<atlantis::asset_system::AssetId> distinctMeshIds;
  std::vector<atlantis::asset_system::AssetId> distinctMaterialIds;
  for (std::size_t i = 0; i < scene.nodeCount(); ++i) {
    if (const auto& node = scene.node(i); node.renderable.has_value()) {
      const atlantis::asset_system::AssetId meshId = node.renderable->meshAsset;
      if (std::find(distinctMeshIds.begin(), distinctMeshIds.end(), meshId) == distinctMeshIds.end()) {
        distinctMeshIds.push_back(meshId);
      }
      if (node.renderable->materialAsset.has_value()) {
        const atlantis::asset_system::AssetId materialId = *node.renderable->materialAsset;
        if (std::find(distinctMaterialIds.begin(), distinctMaterialIds.end(), materialId) ==
            distinctMaterialIds.end()) {
          distinctMaterialIds.push_back(materialId);
        }
      }
    }
  }

  // (d) Phase 1: resolve every mesh AND material id -- no I/O, no Entity
  // yet, same order as (c). An unresolved material id fails the whole
  // scene load exactly like an unresolved mesh id already does (Spec
  // 0018 D4 case 2 -- never a silent fallback to the built-in Material).
  // Plan 0065 P4: an id `loaded` already holds was resolved when it loaded.
  std::vector<const AssetCatalogRecord*> resolvedMeshEntries;  // parallel to distinctMeshIds; null when loaded
  for (atlantis::asset_system::AssetId id : distinctMeshIds) {
    if (meshLoaded(id)) {
      resolvedMeshEntries.push_back(nullptr);
      continue;
    }
    auto resolved = resolveDependency(catalog, id, CatalogAssetType::Mesh);
    if (resolved.isErr()) return ResultT::Err(resolved.error());
    resolvedMeshEntries.push_back(resolved.value());
  }
  std::vector<const AssetCatalogRecord*> resolvedMaterialEntries;  // parallel to distinctMaterialIds
  for (atlantis::asset_system::AssetId id : distinctMaterialIds) {
    if (materialLoaded(id)) {
      resolvedMaterialEntries.push_back(nullptr);
      continue;
    }
    auto resolved = resolveDependency(catalog, id, CatalogAssetType::Material);
    if (resolved.isErr()) return ResultT::Err(resolved.error());
    resolvedMaterialEntries.push_back(resolved.value());
  }

  // (e) Phase 2: load, same order as (c)/(d) -- distinctMeshIds' own
  // index order IS the mesh load order; the map below is populated in
  // that order but is a keyed store, never iterated afterward in any
  // order-sensitive way. device is only ever dereferenced here, and
  // only when distinctMeshIds is non-empty -- see this function's own
  // header comment on why a test may pass nullptr otherwise.
  LoadedDependencies out;
  out.meshIds = distinctMeshIds;
  out.materialIds = distinctMaterialIds;
  for (std::size_t i = 0; i < distinctMeshIds.size(); ++i) {
    if (resolvedMeshEntries[i] == nullptr) continue;  // Plan 0065 P4: reused
    auto meshAssetResult = atlantis::asset_system::loadStaticMeshAsset(resolvedMeshEntries[i]->artifact,
                                                                        resolvedMeshEntries[i]->metadata);
    if (meshAssetResult.isErr()) {
      ATLANTIS_LOG_ERROR("loadStaticMeshAsset() failed for a scene dependency");
      return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
    }
    const atlantis::asset_system::StaticMeshAssetData& meshAssetData = meshAssetResult.value();
    ATLANTIS_CHECK_MSG(device != nullptr, "loadAndBakeScene(): a real Device is required once a scene has "
                                           "at least one distinct mesh dependency to load");
    // Spec 0039 Requirement 6 / ADR-0087: the composition-root
    // translation between the Asset System's own MeshIndexType and the
    // RHI's IndexType, which ADR-0043 forbids those two modules from
    // sharing. Reading the wrong accessor for the asset's own width is
    // a precondition violation, so this branch is what keeps a
    // schema-5 dependency from aborting here -- one scene may mix both
    // widths freely.
    auto createResult = meshAssetData.indexType() == atlantis::asset_system::MeshIndexType::Uint32
                             ? createMesh(*device, vertexInputLayout, meshAssetData.vertexBytes().data(),
                                          meshAssetData.vertexBytes().size(), meshAssetData.indices32().data(),
                                          static_cast<std::uint32_t>(meshAssetData.indices32().size()),
                                          ATL_DEBUG_NAME("mesh:" + atlantis::asset_system::toHexString(distinctMeshIds[i])))
                             : createMesh(*device, vertexInputLayout, meshAssetData.vertexBytes().data(),
                                          meshAssetData.vertexBytes().size(), meshAssetData.indices().data(),
                                          static_cast<std::uint32_t>(meshAssetData.indices().size()),
                                          ATL_DEBUG_NAME("mesh:" + atlantis::asset_system::toHexString(distinctMeshIds[i])));
    if (createResult.isErr()) {
      ATLANTIS_LOG_ERROR("createMesh() failed for a scene dependency");
      return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
    }
    out.meshResourceMap.emplace(distinctMeshIds[i], std::move(createResult.value()));
    // Plan 0062 P5 (ADR-0123 D2): the same asset data, before it is dropped.
    if (retainPickGeometry) {
      auto pick = meshAssetData.indexType() == atlantis::asset_system::MeshIndexType::Uint32
          ? detail::buildPickGeometry(vertexInputLayout, meshAssetData.vertexBytes(), meshAssetData.indices32())
          : detail::buildPickGeometry(vertexInputLayout, meshAssetData.vertexBytes(), meshAssetData.indices());
      pick.assetGuid = resolvedMeshEntries[i]->guid;
      out.pickGeometry.emplace(distinctMeshIds[i], std::move(pick));
    }
  }

  // Plan 0018 Section P11: load each distinct material's own CPU-only
  // data, then resolve+load its own referenced texture the same
  // value-level-only way (deduplicated by texture AssetId into its own
  // map -- two materials naming the same texture load it once, D10).
  // Neither loadMaterialAsset() nor loadTextureAsset() names or
  // constructs any RHI type -- no SampledTexture/Sampler/Pipeline/
  // Material exists anywhere in this function, matching Spec 0018 D8
  // Phase 1's own hard constraint (no RenderTarget exists yet at this
  // point in initializeSteps()).
  // Plan 0065 P4: a texture `loaded` holds is reused, never loaded again.
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::MaterialAssetData>& materialDataMap =
      out.materialDataMap;
  std::unordered_map<atlantis::asset_system::AssetId, atlantis::asset_system::TextureAssetData>& textureDataMap =
      out.textureDataMap;
  const auto haveTexture = [&](atlantis::asset_system::AssetId id) {
    return textureDataMap.contains(id) || (loaded && loaded->textures.contains(id));
  };
  const auto textureOf = [&](atlantis::asset_system::AssetId id) -> const atlantis::asset_system::TextureAssetData& {
    const auto found = textureDataMap.find(id);
    return found != textureDataMap.end() ? found->second : loaded->textures.at(id);
  };
  const auto referenceTexture = [&](atlantis::asset_system::AssetId id) {
    if (id != 0 && std::find(out.textureIds.begin(), out.textureIds.end(), id) == out.textureIds.end()) {
      out.textureIds.push_back(id);
    }
  };
  for (std::size_t i = 0; i < distinctMaterialIds.size(); ++i) {
    if (resolvedMaterialEntries[i] == nullptr) {  // Plan 0065 P4: reused, its textures with it
      const atlantis::asset_system::MaterialAssetData& reused = loaded->materials.at(distinctMaterialIds[i]);
      referenceTexture(reused.textureAsset);
      referenceTexture(reused.normalMapTexture);
      referenceTexture(reused.emissiveTexture);
      referenceTexture(reused.metallicRoughnessMap);
      referenceTexture(reused.occlusionMap);
      continue;
    }
    const auto& materialEntry = *resolvedMaterialEntries[i];
    auto materialAssetResult = atlantis::asset_system::loadMaterialAsset(materialEntry.artifact, materialEntry.metadata,
                                                                          &materialEntry);
    if (materialAssetResult.isErr()) {
      ATLANTIS_LOG_ERROR("loadMaterialAsset() failed for a scene dependency");
      return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
    }
    const atlantis::asset_system::MaterialAssetData& materialAssetData = materialAssetResult.value();

    namespace as = atlantis::asset_system;
    const auto usesManagedDataMapInOtherSlot = [&](as::AssetId id) {
      const auto* record = id ? catalog.find(id) : nullptr;
      return record && (as::isMetallicRoughnessSource(record->source) || as::isOcclusionSource(record->source));
    };
    if (usesManagedDataMapInOtherSlot(materialAssetData.textureAsset) ||
        usesManagedDataMapInOtherSlot(materialAssetData.normalMapTexture) ||
        usesManagedDataMapInOtherSlot(materialAssetData.emissiveTexture) ||
        usesManagedDataMapInOtherSlot(materialAssetData.macroTintMap) ||
        usesManagedDataMapInOtherSlot(materialAssetData.layerAlbedoHeightAtlas) ||
        usesManagedDataMapInOtherSlot(materialAssetData.layerNormalAtlas) ||
        usesManagedDataMapInOtherSlot(materialAssetData.layerArmAtlas) ||
        usesManagedDataMapInOtherSlot(materialAssetData.splatWeightMap1) ||
        usesManagedDataMapInOtherSlot(materialAssetData.layerAlbedoHeightArray) ||
        usesManagedDataMapInOtherSlot(materialAssetData.layerNormalArray) ||
        usesManagedDataMapInOtherSlot(materialAssetData.layerArmArray)) {
      ATLANTIS_LOG_ERROR("Managed data map is used in another material slot");
      return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
    }

    if (!haveTexture(materialAssetData.textureAsset)) {
      auto textureResolved = resolveDependency(catalog, materialAssetData.textureAsset, CatalogAssetType::Texture);
      if (textureResolved.isErr()) return ResultT::Err(textureResolved.error());
      const AssetCatalogRecord* textureEntry = textureResolved.value();
      auto textureAssetResult =
          atlantis::asset_system::loadTextureAsset(textureEntry->artifact, textureEntry->metadata);
      if (textureAssetResult.isErr()) {
        ATLANTIS_LOG_ERROR("loadTextureAsset() failed for a material's own referenced texture");
        return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
      }
      textureDataMap.emplace(materialAssetData.textureAsset, std::move(textureAssetResult.value()));
    }

    // Plan 0023 Milestone 5 (ADR-0066 item 6): PbrDirectLit-only base-
    // color-texture Rgba8Srgb requirement -- cookMaterial() can never
    // run this check (it never resolves its own texture reference,
    // ADR-0059 Decision 7), so this is the first point in the pipeline
    // with both this material's own kind and its resolved texture's own
    // real colorSpace. Looked up uniformly here, not duplicated into
    // both branches above -- correct whether this material's own
    // texture was just loaded this iteration or already present in
    // textureDataMap from an earlier material's own dedup (D10). Every
    // existing UnlitTextured/LitTextured Material is unaffected.
    if (materialAssetData.kind == atlantis::asset_system::MaterialKind::PbrDirectLit) {
      const atlantis::asset_system::TextureAssetData& textureData = textureOf(materialAssetData.textureAsset);
      if (textureData.colorSpace != atlantis::asset_system::TextureColorSpace::Srgb) {
        ATLANTIS_LOG_ERROR("PbrDirectLit material's own base-color texture is not Rgba8Srgb");
        return ResultT::Err(RuntimeInitError::PbrBaseColorTextureNotSrgb);
      }
    }
    if (materialAssetData.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplat) {
      const auto& splatWeightData = textureOf(materialAssetData.textureAsset);
      if (splatWeightData.colorSpace != atlantis::asset_system::TextureColorSpace::Unorm) {
        ATLANTIS_LOG_ERROR("PbrTerrainSplat splat weight map texture must be Unorm");
        return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
      }
      const auto loadTerrainTex = [&](atlantis::asset_system::AssetId texId,
                                      atlantis::asset_system::TextureColorSpace expectedSpace,
                                      const char* roleName) -> std::optional<RuntimeInitError> {
        if (!haveTexture(texId)) {
          auto resolved = resolveDependency(catalog, texId, CatalogAssetType::Texture);
          if (resolved.isErr()) return resolved.error();
          const AssetCatalogRecord* entry = resolved.value();
          auto decoded = atlantis::asset_system::loadTextureAsset(entry->artifact, entry->metadata);
          if (decoded.isErr()) {
            ATLANTIS_LOG_ERROR("loadTextureAsset() failed for PbrTerrainSplat {} texture", roleName);
            return RuntimeInitError::SceneDependencyLoadFailed;
          }
          textureDataMap.emplace(texId, std::move(decoded.value()));
        }
        if (textureOf(texId).colorSpace != expectedSpace) {
          ATLANTIS_LOG_ERROR("PbrTerrainSplat {} texture color space mismatch", roleName);
          return RuntimeInitError::SceneDependencyLoadFailed;
        }
        return std::nullopt;
      };
      if (const auto err = loadTerrainTex(materialAssetData.macroTintMap, as::TextureColorSpace::Srgb, "macro_tint_map"))
        return ResultT::Err(*err);
      if (const auto err = loadTerrainTex(materialAssetData.layerAlbedoHeightAtlas, as::TextureColorSpace::Srgb,
                                          "layer_albedo_height_atlas"))
        return ResultT::Err(*err);
      if (const auto err =
              loadTerrainTex(materialAssetData.layerNormalAtlas, as::TextureColorSpace::Unorm, "layer_normal_atlas"))
        return ResultT::Err(*err);
      if (const auto err =
              loadTerrainTex(materialAssetData.layerArmAtlas, as::TextureColorSpace::Unorm, "layer_arm_atlas"))
        return ResultT::Err(*err);
    }
    if (materialAssetData.kind == atlantis::asset_system::MaterialKind::PbrTerrainSplatArray) {
      const auto& splatWeight0 = textureOf(materialAssetData.textureAsset);
      if (splatWeight0.colorSpace != as::TextureColorSpace::Unorm || splatWeight0.isArray) {
        ATLANTIS_LOG_ERROR("PbrTerrainSplatArray splat weight map 0 must be 2D Unorm");
        return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
      }
      const auto loadTerrainArrayTex = [&](as::AssetId texId, as::TextureColorSpace expectedSpace, bool expectArray,
                                           std::uint32_t minLayers,
                                           const char* roleName) -> std::optional<RuntimeInitError> {
        if (!haveTexture(texId)) {
          auto resolved = resolveDependency(catalog, texId, CatalogAssetType::Texture);
          if (resolved.isErr()) return resolved.error();
          const AssetCatalogRecord* entry = resolved.value();
          auto decoded = as::loadTextureAsset(entry->artifact, entry->metadata);
          if (decoded.isErr()) {
            ATLANTIS_LOG_ERROR("loadTextureAsset() failed for PbrTerrainSplatArray {} texture", roleName);
            return RuntimeInitError::SceneDependencyLoadFailed;
          }
          textureDataMap.emplace(texId, std::move(decoded.value()));
        }
        const auto& tex = textureOf(texId);
        if (tex.colorSpace != expectedSpace || tex.isArray != expectArray ||
            (expectArray && tex.arrayLayers < minLayers)) {
          ATLANTIS_LOG_ERROR("PbrTerrainSplatArray {} texture format/dimension/layer count mismatch", roleName);
          return RuntimeInitError::SceneDependencyLoadFailed;
        }
        return std::nullopt;
      };
      if (materialAssetData.splatWeightMap1 != 0) {
        if (const auto err = loadTerrainArrayTex(materialAssetData.splatWeightMap1, as::TextureColorSpace::Unorm, false,
                                                 1u, "splat_weight_map_1")) {
          return ResultT::Err(*err);
        }
      }
      if (const auto err = loadTerrainArrayTex(materialAssetData.macroTintMap, as::TextureColorSpace::Srgb, false, 1u,
                                               "macro_tint_map")) {
        return ResultT::Err(*err);
      }
      const std::uint32_t reqLayers = static_cast<std::uint32_t>(materialAssetData.layerCount);
      if (const auto err = loadTerrainArrayTex(materialAssetData.layerAlbedoHeightArray, as::TextureColorSpace::Srgb,
                                               true, reqLayers, "layer_albedo_height_array")) {
        return ResultT::Err(*err);
      }
      if (const auto err = loadTerrainArrayTex(materialAssetData.layerNormalArray, as::TextureColorSpace::Unorm, true,
                                               reqLayers, "layer_normal_array")) {
        return ResultT::Err(*err);
      }
      if (const auto err = loadTerrainArrayTex(materialAssetData.layerArmArray, as::TextureColorSpace::Unorm, true,
                                               reqLayers, "layer_arm_array")) {
        return ResultT::Err(*err);
      }
    }

    // Plan 0029 Section P8 (ADR-0074 Section 1 item 6): the optional
    // normal-map texture -- resolved/loaded/deduplicated through the
    // same textureDataMap the base-color texture already uses (no new
    // map, no new cache), then cross-validated for Unorm exactly like
    // the base-color texture's own Srgb requirement above. A material
    // with no normal map (normalMapTexture == 0) is completely
    // unaffected.
    if (materialAssetData.normalMapTexture != 0 && !haveTexture(materialAssetData.normalMapTexture)) {
      auto normalMapResolved =
          resolveDependency(catalog, materialAssetData.normalMapTexture, CatalogAssetType::Texture);
      if (normalMapResolved.isErr()) return ResultT::Err(normalMapResolved.error());
      const AssetCatalogRecord* normalMapEntry = normalMapResolved.value();
      auto normalMapResult =
          atlantis::asset_system::loadTextureAsset(normalMapEntry->artifact, normalMapEntry->metadata);
      if (normalMapResult.isErr()) {
        ATLANTIS_LOG_ERROR("loadTextureAsset() failed for a material's own referenced normal-map texture");
        return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
      }
      textureDataMap.emplace(materialAssetData.normalMapTexture, std::move(normalMapResult.value()));
    }
    if (materialAssetData.normalMapTexture != 0) {
      const auto& normalMapData = textureOf(materialAssetData.normalMapTexture);
      if (normalMapData.colorSpace != atlantis::asset_system::TextureColorSpace::Unorm) {
        ATLANTIS_LOG_ERROR("PbrDirectLit material's own normal-map texture is not Unorm");
        return ResultT::Err(RuntimeInitError::PbrNormalMapTextureNotUnorm);
      }
    }

    // Plan 0046 Milestone 1 (ADR-0096): the optional emissive texture,
    // resolved/loaded/deduplicated through the same textureDataMap. No
    // colour-space requirement: glTF's emissive is sRGB colour, and a
    // Unorm mask samples just as well.
    if (materialAssetData.emissiveTexture != 0 && !haveTexture(materialAssetData.emissiveTexture)) {
      auto emissiveResolved =
          resolveDependency(catalog, materialAssetData.emissiveTexture, CatalogAssetType::Texture);
      if (emissiveResolved.isErr()) return ResultT::Err(emissiveResolved.error());
      const AssetCatalogRecord* emissiveEntry = emissiveResolved.value();
      auto emissiveResult =
          atlantis::asset_system::loadTextureAsset(emissiveEntry->artifact, emissiveEntry->metadata);
      if (emissiveResult.isErr()) {
        ATLANTIS_LOG_ERROR("loadTextureAsset() failed for a material's own referenced emissive texture");
        return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
      }
      textureDataMap.emplace(materialAssetData.emissiveTexture, std::move(emissiveResult.value()));
    }

    if (const auto packedId = materialAssetData.metallicRoughnessMap) {
      const auto resolved = resolveDependency(catalog, packedId, CatalogAssetType::Texture);
      if (resolved.isErr()) return ResultT::Err(resolved.error());
      const auto& packed = *resolved.value();
      const bool managedPacked = as::isManagedTextureSource(packed.source);
      if ((managedPacked && !as::isMetallicRoughnessSource(packed.source)) || !packed.dependencies.empty() ||
          std::ranges::count(materialEntry.dependencies, packed.guid) != 1) {
        ATLANTIS_LOG_ERROR("Packed metallic-roughness texture has no matching role and unique dependency edge");
        return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
      }
      if (!haveTexture(packedId)) {
        if (managedPacked) {
          auto decoded = as::loadPreviewBaseColorTexture(packed);
          if (decoded.isErr()) return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
          textureDataMap.emplace(packedId, std::move(decoded.value()));
        } else {
          auto decoded = as::loadTextureAsset(packed.artifact, packed.metadata);
          if (decoded.isErr()) return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
          textureDataMap.emplace(packedId, std::move(decoded.value()));
        }
      }
      const auto& texture = textureOf(packedId);
      if (texture.colorSpace != as::TextureColorSpace::Unorm ||
          (managedPacked && (texture.layout != as::TextureDataLayout::Rgba8 || texture.mipCount != 1))) {
        ATLANTIS_LOG_ERROR("Packed metallic-roughness texture must be UNORM (and single-mip RGBA8 when managed)");
        return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
      }
    }
    if (const auto occlusionId = materialAssetData.occlusionMap) {
      const auto resolved = resolveDependency(catalog, occlusionId, CatalogAssetType::Texture);
      if (resolved.isErr()) return ResultT::Err(resolved.error());
      const auto& occlusion = *resolved.value();
      const bool managedOcclusion = as::isManagedTextureSource(occlusion.source);
      if ((managedOcclusion && !as::isOcclusionSource(occlusion.source)) || !occlusion.dependencies.empty() ||
          std::ranges::count(materialEntry.dependencies, occlusion.guid) != 1) {
        ATLANTIS_LOG_ERROR("Occlusion texture has no matching role and unique dependency edge");
        return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
      }
      if (!haveTexture(occlusionId)) {
        if (managedOcclusion) {
          auto decoded = as::loadPreviewBaseColorTexture(occlusion);
          if (decoded.isErr()) return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
          textureDataMap.emplace(occlusionId, std::move(decoded.value()));
        } else {
          auto decoded = as::loadTextureAsset(occlusion.artifact, occlusion.metadata);
          if (decoded.isErr()) return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
          textureDataMap.emplace(occlusionId, std::move(decoded.value()));
        }
      }
      const auto& texture = textureOf(occlusionId);
      if (texture.colorSpace != as::TextureColorSpace::Unorm ||
          (managedOcclusion && (texture.layout != as::TextureDataLayout::Rgba8 || texture.mipCount != 1))) {
        ATLANTIS_LOG_ERROR("Occlusion texture must be UNORM (and single-mip RGBA8 when managed)");
        return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
      }
    }
    referenceTexture(materialAssetData.occlusionMap);
    referenceTexture(materialAssetData.metallicRoughnessMap);
    referenceTexture(materialAssetData.textureAsset);
    referenceTexture(materialAssetData.normalMapTexture);
    referenceTexture(materialAssetData.emissiveTexture);
    referenceTexture(materialAssetData.macroTintMap);
    referenceTexture(materialAssetData.layerAlbedoHeightAtlas);
    referenceTexture(materialAssetData.layerNormalAtlas);
    referenceTexture(materialAssetData.layerArmAtlas);
    referenceTexture(materialAssetData.splatWeightMap1);
    referenceTexture(materialAssetData.layerAlbedoHeightArray);
    referenceTexture(materialAssetData.layerNormalArray);
    referenceTexture(materialAssetData.layerArmArray);
    materialDataMap.emplace(distinctMaterialIds[i], materialAssetData);
  }

  if (const auto index = scene.planarReflectionIndex()) {
    const auto& receiver = *scene.node(*index).renderable;
    const auto material = *receiver.materialAsset;
    const auto candidate = materialDataMap.find(material);
    const auto& recipe = candidate != materialDataMap.end() ? candidate->second : loaded->materials.at(material);
    if (recipe.kind != asset_system::MaterialKind::PbrDirectLit || recipe.alphaMode != asset_system::MaterialAlphaMode::Blend) {
      ATLANTIS_LOG_ERROR("Planar reflection requires a Blend PBR material");
      return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
    }
    const auto record = resolveDependency(catalog, receiver.meshAsset, CatalogAssetType::Mesh);
    if (record.isErr()) return ResultT::Err(record.error());
    const auto mesh = asset_system::loadStaticMeshAsset(record.value()->artifact, record.value()->metadata);
    if (mesh.isErr()) return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
    const auto& data = mesh.value();
    const auto geometry = data.indexType() == asset_system::MeshIndexType::Uint32
        ? detail::buildPickGeometry(vertexInputLayout, data.vertexBytes(), data.indices32())
        : detail::buildPickGeometry(vertexInputLayout, data.vertexBytes(), data.indices());
    out.planarSurface = findPlanarSurface(geometry);
    if (!out.planarSurface) {
      ATLANTIS_LOG_ERROR("Planar reflection requires one consistently wound coplanar mesh");
      return ResultT::Err(RuntimeInitError::SceneDependencyLoadFailed);
    }
  }

  return ResultT::Ok(std::move(out));
}

}  // namespace

std::optional<atlantis::world::ecs::EntityId> resolveLocalShadowLight(
    const atlantis::asset_system::ValidatedSceneData& scene, const atlantis::world::BakedScene& baked) {
  const auto index = scene.localShadowLightIndex();
  return index ? baked.entities.find(scene.entityGuid(*index)) : std::nullopt;
}

static std::optional<PlanarReceiver> resolvePlanarReceiver(const asset_system::ValidatedSceneData& scene,
    const world::BakedScene& baked, const std::optional<PlanarSurface>& surface) {
  if (!surface) return {};
  const auto index = *scene.planarReflectionIndex();
  const auto entity = baked.entities.find(scene.entityGuid(index));
  if (!entity) return {};
  const auto& renderable = *scene.node(index).renderable;
  return PlanarReceiver{*entity, renderable.meshAsset, *renderable.materialAsset, *surface};
}

Result<asset_system::ValidatedSceneData, RuntimeInitError> decodeCatalogScene(
    const asset_system::AssetCatalog& catalog, const asset_system::AssetGuid& sceneGuid) {
  using ResultT = Result<asset_system::ValidatedSceneData, RuntimeInitError>;
  const AssetCatalogRecord* sceneRecord = catalog.find(sceneGuid);
  if (sceneRecord == nullptr || sceneRecord->type != CatalogAssetType::Scene) {
    ATLANTIS_LOG_ERROR("the configured scene GUID is not a scene record in the catalog");
    return ResultT::Err(RuntimeInitError::SceneNotInCatalog);
  }
  if (!isSupportedArtifactSchema(sceneRecord->type, sceneRecord->artifactSchema)) {
    ATLANTIS_LOG_ERROR("the scene record's artifact schema is not supported by this Runtime");
    return ResultT::Err(RuntimeInitError::UnsupportedArtifactSchema);
  }
  auto sceneResult = atlantis::asset_system::decodeScene(sceneRecord->artifact, sceneRecord->metadata);
  if (sceneResult.isErr()) {
    ATLANTIS_LOG_ERROR("decodeScene() failed");
    return ResultT::Err(RuntimeInitError::SceneArtifactLoadFailed);
  }
  const auto environment = sceneResult.value().environment();
  const auto expectedSchema = asset_system::sceneArtifactSchema(environment.has_value(),
      sceneResult.value().localShadowLightIndex().has_value(), sceneResult.value().planarReflectionIndex().has_value(),
      sceneResult.value().hasShadowGrade(), sceneResult.value().hasShadowDepthOffset(),
      sceneResult.value().hasAmbientOcclusion(), sceneResult.value().hasTemporalAntialiasing(),
      sceneResult.value().hasScreenSpaceDiffuseGi(), sceneResult.value().hasLookLutSettings(),
      sceneResult.value().hasDepthOfFieldSettings(), sceneResult.value().hasShadowCoverage(),
      sceneResult.value().blackSkyBackground(), sceneResult.value().hasShadowPcf(),
      sceneResult.value().hasLensSettings(), sceneResult.value().hasAmbientOcclusionParams(),
      sceneResult.value().hasShadowCascades(), sceneResult.value().hasAreaLightsOrEmissiveOverride());
  if (sceneRecord->artifactSchema != expectedSchema)
    return ResultT::Err(RuntimeInitError::UnsupportedArtifactSchema);
  std::size_t environmentEdges = 0;
  for (const auto& dependency : sceneRecord->dependencies) {
    const auto* record = catalog.find(dependency);
    if (!record || record->type != CatalogAssetType::Environment) continue;
    if (!environment || dependency != *environment) {
      ATLANTIS_LOG_ERROR("scene has an unexpected environment dependency {}", asset_system::toString(dependency));
      return ResultT::Err(RuntimeInitError::EnvironmentLoadFailed);
    }
    ++environmentEdges;
  }
  if (environment && environmentEdges != 1) {
    ATLANTIS_LOG_ERROR("scene environment {} is missing its cooked catalog dependency", asset_system::toString(*environment));
    return ResultT::Err(RuntimeInitError::EnvironmentLoadFailed);
  }
  return ResultT::Ok(std::move(sceneResult.value()));
}

namespace {
[[nodiscard]] Result<LoadedScene, RuntimeInitError> loadSceneAndDependencies(
    const BootstrapConfig& config, atlantis::rhi::Device* device,
    const atlantis::rhi::VertexInputLayout& vertexInputLayout,
    const AssetCatalog* catalog, std::optional<asset_system::ValidatedSceneData> decoded) {
  using ResultT = Result<LoadedScene, RuntimeInitError>;
  std::optional<AssetCatalog> localCatalog;
  if (!catalog) {
    auto loaded = asset_system::loadAssetCatalog(config.assetCatalogPath);
    if (loaded.isErr()) {
      ATLANTIS_LOG_ERROR("loadAssetCatalog() failed: {}", toString(loaded.error()));
      return ResultT::Err(RuntimeInitError::AssetCatalogLoadFailed);
    }
    localCatalog.emplace(std::move(loaded.value()));
    catalog = &*localCatalog;
  }
  if (!decoded) {
    auto loaded = decodeCatalogScene(*catalog, config.sceneAsset);
    if (loaded.isErr()) return ResultT::Err(loaded.error());
    decoded.emplace(std::move(loaded.value()));
  }
  auto& scene = *decoded;

  // (c)-(e), with nothing loaded yet.
  const bool retainMeshGeom = config.retainPickGeometry || (config.diffuseGiMode != DiffuseGiMode::Legacy);
  auto dependencies = loadDependencies(*catalog, scene, nullptr, device, vertexInputLayout, retainMeshGeom);
  if (dependencies.isErr()) return ResultT::Err(dependencies.error());
  LoadedDependencies& parts = dependencies.value();
  return ResultT::Ok(LoadedScene{std::move(scene), parts.planarSurface, std::move(parts.meshResourceMap), std::move(parts.materialDataMap),
                                  std::move(parts.textureDataMap), std::move(parts.pickGeometry)});
}

}  // namespace

std::vector<SceneRigCandidate> collectSceneRigCandidates(const asset_system::ValidatedSceneData& scene) {
  const std::size_t n = scene.nodeCount();
  std::unordered_map<std::size_t, std::vector<asset_system::EntityGuid>> partsByRoot;
  for (std::size_t i = 0; i < n; ++i) {
    if (!scene.node(i).renderable.has_value()) continue;
    // Attach each renderable part only to its nearest non-Renderable ancestor root candidate
    // so every skinned part has a single deterministic owning rig root (N02).
    for (auto p = scene.parentOf(i); p.has_value(); p = scene.parentOf(*p)) {
      if (!scene.node(*p).renderable.has_value()) {
        partsByRoot[*p].push_back(scene.entityGuid(i));
        break;
      }
    }
  }
  std::vector<SceneRigCandidate> out;
  out.reserve(partsByRoot.size());
  for (std::size_t i = 0; i < n; ++i) {
    if (const auto it = partsByRoot.find(i); it != partsByRoot.end() && !it->second.empty()) {
      out.push_back(SceneRigCandidate{scene.entityGuid(i), std::move(it->second)});
    }
  }
  return out;
}

std::vector<SceneNodeParentLink> collectSceneParentLinks(const asset_system::ValidatedSceneData& scene) {
  std::vector<SceneNodeParentLink> out;
  const std::size_t n = scene.nodeCount();
  out.reserve(n);
  for (std::size_t i = 0; i < n; ++i) {
    if (const auto parent = scene.parentOf(i); parent.has_value()) {
      out.push_back(SceneNodeParentLink{scene.entityGuid(i), scene.entityGuid(*parent)});
    }
  }
  return out;
}

atlantis::Result<SceneLoadOutcome, RuntimeInitError> loadAndBakeScene(
    const BootstrapConfig& config, atlantis::rhi::Device* device,
    const atlantis::rhi::VertexInputLayout& vertexInputLayout, const AssetCatalog* catalog,
    std::optional<asset_system::ValidatedSceneData> decoded) {
  using ResultT = atlantis::Result<SceneLoadOutcome, RuntimeInitError>;
  auto loaded = loadSceneAndDependencies(config, device, vertexInputLayout, catalog, std::move(decoded));
  if (loaded.isErr()) return ResultT::Err(loaded.error());
  LoadedScene& parts = loaded.value();

  // (f) Bake -- infallible (Spec 0051 ruling Q5 E1): the Runtime World.
  atlantis::world::BakedScene baked = atlantis::world::bakeScene(parts.scene);
  const auto localShadowLight = resolveLocalShadowLight(parts.scene, baked);
  const auto receiver = resolvePlanarReceiver(parts.scene, baked, parts.planarSurface);

  std::optional<atlantis::renderer::SceneSurfaceCacheUpload> giCache;
  std::optional<StaticVoxelSceneCache> voxelCache;
  if (config.diffuseGiMode != DiffuseGiMode::Legacy) {
#if defined(__ANDROID__)
    constexpr bool kAndroidMobileGi = true;
#else
    constexpr bool kAndroidMobileGi = false;
#endif
    const bool mobileGiPreset = kAndroidMobileGi || config.renderPath == RenderPath::Forward;
    StaticVoxelSceneCache scrollCache{};
    giCache.emplace(detail::buildSceneSurfaceCacheUpload(baked, parts.pickGeometry, parts.materialDataMap,
                                                         parts.textureDataMap, 1U, std::nullopt, &scrollCache, 1U,
                                                         mobileGiPreset));
    if (giCache->refusal.empty()) {
      if (config.retainPickGeometry) {
        scrollCache.meshes = std::make_shared<StaticVoxelMeshMap>(parts.pickGeometry);
      } else {
        scrollCache.meshes = std::make_shared<StaticVoxelMeshMap>(std::move(parts.pickGeometry));
        parts.pickGeometry.clear();
      }
      voxelCache.emplace(std::move(scrollCache));
    } else if (!config.retainPickGeometry) {
      parts.pickGeometry.clear();
    }
  }

  auto rigCandidates = collectSceneRigCandidates(parts.scene);
  auto parentLinks = collectSceneParentLinks(parts.scene);
  return ResultT::Ok(SceneLoadOutcome{std::move(baked), std::move(parts.meshResourceMap),
                                       std::move(parts.materialDataMap), std::move(parts.textureDataMap),
                                       config.sceneAsset, std::move(parts.pickGeometry), localShadowLight, receiver,
                                       std::move(giCache), std::move(voxelCache), std::move(rigCandidates),
                                       std::move(parentLinks)});
}

atlantis::Result<SceneReloadOutcome, RuntimeInitError> loadSceneForReload(
    const std::string& assetCatalogPath, const atlantis::asset_system::ValidatedSceneData& scene,
    const LoadedSceneResources& loaded, atlantis::rhi::Device* device,
    const atlantis::rhi::VertexInputLayout& vertexInputLayout, bool retainPickGeometry) {
  using ResultT = atlantis::Result<SceneReloadOutcome, RuntimeInitError>;
  ATL_PROFILE_SCOPE("SceneReloadLoad");
  // (a) The catalog, read again: it is the build's, and a reload resolves
  // exactly as a fresh start would.
  auto catalogResult = atlantis::asset_system::loadAssetCatalog(assetCatalogPath);
  if (catalogResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadAssetCatalog() failed: {}", toString(catalogResult.error()));
    return ResultT::Err(RuntimeInitError::AssetCatalogLoadFailed);
  }
  // (c)-(e) against what is loaded, then (f).
  auto dependencies =
      loadDependencies(catalogResult.value(), scene, &loaded, device, vertexInputLayout, retainPickGeometry);
  if (dependencies.isErr()) return ResultT::Err(dependencies.error());
  LoadedDependencies& parts = dependencies.value();
  auto baked = atlantis::world::bakeScene(scene);
  const auto localShadowLight = resolveLocalShadowLight(scene, baked);
  const auto receiver = resolvePlanarReceiver(scene, baked, parts.planarSurface);
  return ResultT::Ok(SceneReloadOutcome{std::move(baked), std::move(parts.meshResourceMap),
                                         std::move(parts.pickGeometry), std::move(parts.materialDataMap),
                                         std::move(parts.textureDataMap), std::move(parts.meshIds),
                                         std::move(parts.materialIds), std::move(parts.textureIds), localShadowLight, receiver});
}

}  // namespace atlantis::runtime
