#include <atlantis/asset_system/load_material.h>

#include "preview_file.h"

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/material_artifact.h>
#include <atlantis/asset_system/material_metadata.h>
#include <atlantis/asset_system/material_source.h>

#include <fstream>
#include <sstream>

namespace atlantis::asset_system {

namespace {

// Duplicated from load_texture.cpp's own identical helpers rather than
// shared, matching that file's own file-local, not-exported precedent.
[[nodiscard]] bool readFileBytes(const std::filesystem::path& path, std::vector<std::byte>& out) {
  std::ifstream file(path, std::ios::binary);
  if (!file.is_open()) return false;
  file.seekg(0, std::ios::end);
  const auto size = file.tellg();
  if (size < 0) return false;
  out.resize(static_cast<std::size_t>(size));
  file.seekg(0, std::ios::beg);
  if (!out.empty()) {
    file.read(reinterpret_cast<char*>(out.data()), static_cast<std::streamsize>(out.size()));
  }
  return static_cast<bool>(file) || file.eof();
}

[[nodiscard]] bool readFileText(const std::filesystem::path& path, std::string& out) {
  std::ifstream file(path, std::ios::binary);
  if (!file.is_open()) return false;
  std::ostringstream buffer;
  buffer << file.rdbuf();
  if (file.bad()) return false;
  out = buffer.str();
  return true;
}

atlantis::Result<MaterialAssetData, MaterialLoadError> decodeLoadedMaterial(
    const std::vector<std::byte>& artifactBytes, std::string_view metadataText,
    const AssetCatalogRecord* expected = nullptr) {
  using ResultT = atlantis::Result<MaterialAssetData, MaterialLoadError>;

  auto artifactResult = decodeMaterialArtifact(artifactBytes);
  if (artifactResult.isErr()) return ResultT::Err(MaterialLoadError::ArtifactDecodeFailed);

  const auto metadataResult = parseMaterialMetadata(metadataText);
  if (metadataResult.isErr()) return ResultT::Err(MaterialLoadError::MetadataParseFailed);

  const DecodedMaterialArtifact& artifact = artifactResult.value();
  const MaterialMetadata& metadata = metadataResult.value();

  const bool expectedMirror = expected && (expected->sourceSchema == kMirrorMaterialSourceSchemaVersion ||
                                           expected->sourceSchema == kMappedMirrorMaterialSourceSchemaVersion);
  if (expected && (expected->artifactSchema != artifact.schemaVersion ||
                   expected->guid != metadata.assetGuid || expected->assetId != metadata.assetId ||
                   artifact.mirrorBackfaceNormal != expectedMirror ||
                   (artifact.schemaVersion == kMirrorMaterialArtifactSchemaVersion) !=
                       (expected->sourceSchema == kMirrorMaterialSourceSchemaVersion) ||
                   (artifact.schemaVersion == kMappedMirrorMaterialArtifactSchemaVersion) !=
                       (expected->sourceSchema == kMappedMirrorMaterialSourceSchemaVersion) ||
                   (artifact.schemaVersion == kTerrainSplatMaterialArtifactSchemaVersion) !=
                       (expected->sourceSchema == kTerrainSplatMaterialSourceSchemaVersion) ||
                   (artifact.schemaVersion == kTerrainSplatArrayMaterialArtifactSchemaVersion) !=
                       (expected->sourceSchema == kTerrainSplatArrayMaterialSourceSchemaVersion) ||
                   (artifact.schemaVersion == kCombinedMaterialArtifactSchemaVersion) !=
                       (expected->sourceSchema == kCombinedMaterialSourceSchemaVersion))) {
    return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
  }
  if (artifact.kind != metadata.kind || artifact.textureAsset != metadata.textureAsset) {
    return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
  }
  // Plan 0023 Milestone 1 (ADR-0066 item 4): the three new fields are
  // cross-validated exactly as kind/textureAsset already are above --
  // both sides are written from the identical cook-time values, so an
  // exact, non-tolerant comparison is correct, not merely convenient.
  for (std::size_t i = 0; i < 4; ++i) {
    if (artifact.baseColorFactor[i] != metadata.baseColorFactor[i]) {
      return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
    }
  }
  if (artifact.metallicFactor != metadata.metallicFactor || artifact.roughnessFactor != metadata.roughnessFactor) {
    return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
  }
  // Plan 0029 Section P6/ADR-0074 Section 1: normalMapTexture cross-
  // validated identically.
  if (artifact.normalMapTexture != metadata.normalMapTexture) {
    return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
  }
  // Plan 0035 Milestone 2/ADR-0081: clearcoatFactor/clearcoatRoughness
  // cross-validated identically.
  if (artifact.clearcoatFactor != metadata.clearcoatFactor ||
      artifact.clearcoatRoughness != metadata.clearcoatRoughness) {
    return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
  }
  // Plan 0035 Milestone 3/ADR-0081: sheenColor/sheenRoughness cross-
  // validated identically.
  for (std::size_t i = 0; i < 3; ++i) {
    if (artifact.sheenColor[i] != metadata.sheenColor[i]) {
      return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
    }
  }
  if (artifact.sheenRoughness != metadata.sheenRoughness) {
    return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
  }
  // Plan 0035 Milestone 4/ADR-0081: anisotropyFactor/anisotropyRotation
  // cross-validated identically.
  if (artifact.anisotropyFactor != metadata.anisotropyFactor ||
      artifact.anisotropyRotation != metadata.anisotropyRotation) {
    return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
  }
  // Plan 0041 Milestone 1: emissiveFactor cross-validated identically.
  for (std::size_t i = 0; i < 3; ++i) {
    if (artifact.emissiveFactor[i] != metadata.emissiveFactor[i]) {
      return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
    }
  }
  // Plan 0042 Milestone 1: alphaMode/alphaCutoff cross-validated identically.
  if (artifact.alphaMode != metadata.alphaMode || artifact.alphaCutoff != metadata.alphaCutoff) {
    return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
  }
  // Plan 0046 Milestone 1 (ADR-0096): emissiveTexture cross-validated
  // identically.
  if (artifact.emissiveTexture != metadata.emissiveTexture ||
      artifact.metallicRoughnessMap != metadata.metallicRoughnessMap ||
      artifact.occlusionMap != metadata.occlusionMap || artifact.mirrorBackfaceNormal != metadata.mirrorBackfaceNormal ||
      artifact.macroTintMap != metadata.macroTintMap ||
      artifact.layerAlbedoHeightAtlas != metadata.layerAlbedoHeightAtlas ||
      artifact.layerNormalAtlas != metadata.layerNormalAtlas || artifact.layerArmAtlas != metadata.layerArmAtlas ||
      artifact.heightContrast != metadata.heightContrast || artifact.macroStrength != metadata.macroStrength ||
      artifact.normalStrength != metadata.normalStrength || artifact.tilingSpace != metadata.tilingSpace ||
      artifact.splatWeightMap1 != metadata.splatWeightMap1 ||
      artifact.layerAlbedoHeightArray != metadata.layerAlbedoHeightArray ||
      artifact.layerNormalArray != metadata.layerNormalArray || artifact.layerArmArray != metadata.layerArmArray ||
      artifact.layerCount != metadata.layerCount || artifact.antiTileStrength != metadata.antiTileStrength ||
      artifact.slopeTriplanarStrength != metadata.slopeTriplanarStrength ||
      artifact.slopeTriplanarThreshold != metadata.slopeTriplanarThreshold ||
      artifact.slopeLayerIndex != metadata.slopeLayerIndex) {
    return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
  }
  for (std::size_t i = 0; i < 4; ++i) {
    if (artifact.layerTiling[i] != metadata.layerTiling[i] ||
        artifact.layerTilingHigh[i] != metadata.layerTilingHigh[i]) {
      return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
    }
  }

  // Self-consistency, not just artifact-vs-metadata agreement: the
  // sidecar's Asset ID must be the key of its GUID (Plan 0047 P8) --
  // mirrors loadTextureAsset()'s own identical check.
  if (metadata.assetId != assetKey(metadata.assetGuid)) {
    return ResultT::Err(MaterialLoadError::MetadataArtifactMismatch);
  }

  MaterialAssetData data;
  data.kind = artifact.kind;
  data.textureAsset = artifact.textureAsset;
  data.filter = artifact.filter;
  data.addressMode = artifact.addressMode;
  for (std::size_t i = 0; i < 4; ++i) data.baseColorFactor[i] = artifact.baseColorFactor[i];
  data.metallicFactor = artifact.metallicFactor;
  data.roughnessFactor = artifact.roughnessFactor;
  data.normalMapTexture = artifact.normalMapTexture;
  data.clearcoatFactor = artifact.clearcoatFactor;
  data.clearcoatRoughness = artifact.clearcoatRoughness;
  for (std::size_t i = 0; i < 3; ++i) data.sheenColor[i] = artifact.sheenColor[i];
  data.sheenRoughness = artifact.sheenRoughness;
  data.anisotropyFactor = artifact.anisotropyFactor;
  for (std::size_t i = 0; i < 3; ++i) data.emissiveFactor[i] = artifact.emissiveFactor[i];
  data.anisotropyRotation = artifact.anisotropyRotation;
  data.alphaMode = artifact.alphaMode;
  data.alphaCutoff = artifact.alphaCutoff;
  data.emissiveTexture = artifact.emissiveTexture;
  data.metallicRoughnessMap = artifact.metallicRoughnessMap;
  data.occlusionMap = artifact.occlusionMap;
  data.mirrorBackfaceNormal = artifact.mirrorBackfaceNormal ? MirrorBackfaceSwitch::On : MirrorBackfaceSwitch::Off;
  data.macroTintMap = artifact.macroTintMap;
  data.layerAlbedoHeightAtlas = artifact.layerAlbedoHeightAtlas;
  data.layerNormalAtlas = artifact.layerNormalAtlas;
  data.layerArmAtlas = artifact.layerArmAtlas;
  for (std::size_t i = 0; i < 4; ++i) data.layerTiling[i] = artifact.layerTiling[i];
  data.heightContrast = artifact.heightContrast;
  data.macroStrength = artifact.macroStrength;
  data.normalStrength = artifact.normalStrength;
  data.tilingSpace = artifact.tilingSpace;
  data.splatWeightMap1 = artifact.splatWeightMap1;
  data.layerAlbedoHeightArray = artifact.layerAlbedoHeightArray;
  data.layerNormalArray = artifact.layerNormalArray;
  data.layerArmArray = artifact.layerArmArray;
  for (std::size_t i = 0; i < 4; ++i) data.layerTilingHigh[i] = artifact.layerTilingHigh[i];
  data.layerCount = artifact.layerCount;
  data.antiTileStrength = artifact.antiTileStrength;
  data.slopeTriplanarStrength = artifact.slopeTriplanarStrength;
  data.slopeTriplanarThreshold = artifact.slopeTriplanarThreshold;
  data.slopeLayerIndex = artifact.slopeLayerIndex;
  return ResultT::Ok(std::move(data));
}

}  // namespace

atlantis::Result<MaterialAssetData, MaterialLoadError> loadMaterialAsset(
    const std::filesystem::path& artifactPath, const std::filesystem::path& metadataPath,
    const AssetCatalogRecord* expected) {
  using ResultT = atlantis::Result<MaterialAssetData, MaterialLoadError>;
  std::vector<std::byte> artifactBytes;
  if (!readFileBytes(artifactPath, artifactBytes)) return ResultT::Err(MaterialLoadError::ArtifactFileUnreadable);

  std::string metadataText;
  if (!readFileText(metadataPath, metadataText)) return ResultT::Err(MaterialLoadError::MetadataFileUnreadable);
  return decodeLoadedMaterial(artifactBytes, metadataText, expected);
}

atlantis::Result<MaterialAssetData, PreviewArtifactLoadError> loadPreviewMaterialAsset(
    const AssetCatalogRecord& record) {
  using E = PreviewArtifactLoadError;
  using R = atlantis::Result<MaterialAssetData, E>;
  if (record.type != CatalogAssetType::Material) return R::Err(E::Invalid);
  std::vector<std::byte> artifactBytes;
  if (const auto error = detail::readPreviewFile(record.artifact, kPreviewMaterialMaxArtifactBytes, artifactBytes)) {
    return R::Err(*error);
  }
  std::string metadataText;
  if (const auto error = detail::readPreviewFile(record.metadata, kPreviewMeshMaxMetadataBytes, metadataText)) {
    return R::Err(*error);
  }
  auto decoded = decodeLoadedMaterial(artifactBytes, metadataText, &record);
  if (decoded.isErr()) return R::Err(E::Invalid);
  return R::Ok(std::move(decoded.value()));
}

}  // namespace atlantis::asset_system
