#include <atlantis/asset_system/cook_material.h>

#include <atlantis/assert.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/logical_path.h>
#include <atlantis/asset_system/material_artifact.h>
#include <atlantis/asset_system/material_metadata.h>
#include <atlantis/asset_system/material_source.h>

#include <cmath>
#include <filesystem>
#include <fstream>
#include <random>
#include <sstream>

namespace atlantis::asset_system {

namespace {

namespace fs = std::filesystem;

// Duplicated from cook_scene.cpp's own identical helpers rather than
// shared, matching that file's own file-local, not-exported precedent
// for exactly this class of helper.
[[nodiscard]] bool writeBytesAtomically(const fs::path& finalPath, const char* data, std::size_t size) {
  std::error_code ec;
  const fs::path dir = finalPath.parent_path();
  if (!dir.empty()) {
    fs::create_directories(dir, ec);
  }

  std::random_device rd;
  const fs::path tempPath =
      dir / (finalPath.filename().string() + ".tmp-" + std::to_string(rd()) + std::to_string(rd()));

  {
    std::ofstream out(tempPath, std::ios::binary | std::ios::trunc);
    if (!out.is_open()) return false;
    out.write(data, static_cast<std::streamsize>(size));
    out.flush();
    if (!out.good()) {
      out.close();
      fs::remove(tempPath, ec);
      return false;
    }
  }

  fs::rename(tempPath, finalPath, ec);
  if (ec) {
    fs::remove(tempPath, ec);
    return false;
  }
  return true;
}

[[nodiscard]] bool writeTextAtomically(const fs::path& finalPath, const std::string& text) {
  return writeBytesAtomically(finalPath, text.data(), text.size());
}

// Plan 0023 Milestone 1 (ADR-0066 item 5): finite and in [0, 1] --
// shared by both the four baseColorFactor components and the two
// scalar factors.
[[nodiscard]] bool isValidFactor(float value) { return std::isfinite(value) && value >= 0.0f && value <= 1.0f; }

// Plan 0041 Milestone 1 (Spec 0041 R2, ADR-0089 Decision 2, ruling O2):
// deliberately NOT isValidFactor() -- emissive carries HDR energy
// (Bistro's factors reach 100), bounded above only by the Rgba16Float
// finite maximum so no material can write inf into the HDR target.
constexpr float kMaxEmissiveComponent = 65504.0f;
[[nodiscard]] bool isValidEmissiveComponent(float value) {
  return std::isfinite(value) && value >= 0.0f && value <= kMaxEmissiveComponent;
}

// Plan 0035 Milestone 4 (ADR-0081): anisotropyFactor's own valid range
// is [-1, 1] (Spec 0035's own field definition), NOT [0, 1] like every
// other factor isValidFactor() above checks -- a real, deliberate
// difference, not an oversight.
[[nodiscard]] bool isValidAnisotropyFactor(float value) {
  return std::isfinite(value) && value >= -1.0f && value <= 1.0f;
}

}  // namespace

atlantis::Result<std::monostate, MaterialCookError> cookMaterial(const std::string& sourceFilePath,
                                                                   const std::string& logicalPathInput,
                                                                   const AssetGuid& assetGuid,
                                                                   const std::string& artifactOutputPath,
                                                                   const std::string& metadataOutputPath) {
  using ResultT = atlantis::Result<std::monostate, MaterialCookError>;
  ATLANTIS_CHECK_MSG(assetGuid != AssetGuid{}, "cookMaterial(): the asset GUID must not be nil");

  // Step 1: read + parse.
  std::ifstream sourceFile(sourceFilePath, std::ios::binary);
  if (!sourceFile.is_open()) return ResultT::Err(MaterialCookError::SourceFileUnreadable);
  std::ostringstream sourceStream;
  sourceStream << sourceFile.rdbuf();
  if (sourceFile.bad()) return ResultT::Err(MaterialCookError::SourceFileUnreadable);
  const std::string sourceText = sourceStream.str();

  const auto parsedResult = parseMaterialSource(sourceText);
  if (parsedResult.isErr()) return ResultT::Err(MaterialCookError::SourceParseFailed);
  const ParsedMaterialSource& parsed = parsedResult.value();

  // Step 2: this material's own identity.
  const auto normalizedSelfResult = normalizeLogicalPath(logicalPathInput);
  if (normalizedSelfResult.isErr()) return ResultT::Err(MaterialCookError::LogicalPathInvalid);
  const std::string& normalizedSelfPath = normalizedSelfResult.value();
  const AssetId selfAssetId = assetKey(assetGuid);

  // Step 3: the referenced textures' keys (Plan 0047 P9, ADR-0097 D2/D3)
  // -- value-level only, never an existence check (ADR-0059 D6/D7). The
  // optional normal map (Plan 0029 P6) and emissive texture (Plan 0046
  // M1) are `0` when absent.
  const AssetId textureAssetId = assetKey(parsed.textureAsset);
  const AssetId normalMapTextureAssetId = parsed.normalMapAsset.has_value() ? assetKey(*parsed.normalMapAsset) : 0;
  const AssetId occlusionMap = parsed.occlusionMapAsset ? assetKey(*parsed.occlusionMapAsset) : 0;
  const AssetId packedMap = parsed.metallicRoughnessMapAsset ? assetKey(*parsed.metallicRoughnessMapAsset) : 0;
  const AssetId emissiveTextureAssetId =
      parsed.emissiveTextureAsset.has_value() ? assetKey(*parsed.emissiveTextureAsset) : 0;
  const AssetId macroTintMapAssetId = parsed.macroTintMapAsset.has_value() ? assetKey(*parsed.macroTintMapAsset) : 0;
  const AssetId layerAlbedoHeightAtlasAssetId =
      parsed.layerAlbedoHeightAtlasAsset.has_value() ? assetKey(*parsed.layerAlbedoHeightAtlasAsset) : 0;
  const AssetId layerNormalAtlasAssetId =
      parsed.layerNormalAtlasAsset.has_value() ? assetKey(*parsed.layerNormalAtlasAsset) : 0;
  const AssetId layerArmAtlasAssetId = parsed.layerArmAtlasAsset.has_value() ? assetKey(*parsed.layerArmAtlasAsset) : 0;
  const AssetId splatWeightMap1AssetId =
      parsed.splatWeightMap1Asset.has_value() ? assetKey(*parsed.splatWeightMap1Asset) : 0;
  const AssetId layerAlbedoHeightArrayAssetId =
      parsed.layerAlbedoHeightArrayAsset.has_value() ? assetKey(*parsed.layerAlbedoHeightArrayAsset) : 0;
  const AssetId layerNormalArrayAssetId =
      parsed.layerNormalArrayAsset.has_value() ? assetKey(*parsed.layerNormalArrayAsset) : 0;
  const AssetId layerArmArrayAssetId =
      parsed.layerArmArrayAsset.has_value() ? assetKey(*parsed.layerArmArrayAsset) : 0;

  // Step 3.5 (Plan 0023 Milestone 1, ADR-0066 item 5; Plan 0035
  // Milestone 2/ADR-0081 widening): value-range validation, both
  // directions -- never a naive parse-and-trust. clearcoatFactor/
  // clearcoatRoughness share MaterialFactorOutOfRange with metallic/
  // roughness (the same "a scalar material factor is out of range"
  // condition, not a new enumerator) -- parseMaterialSource() already
  // guarantees these two are only ever non-default for kind ==
  // PbrClearcoat, so validating them unconditionally here is harmless
  // for every other kind (still their own inert 0.0f default, always
  // in range).
  for (float component : parsed.baseColorFactor) {
    if (!isValidFactor(component)) return ResultT::Err(MaterialCookError::BaseColorFactorOutOfRange);
  }
  if (!isValidFactor(parsed.metallicFactor) || !isValidFactor(parsed.roughnessFactor)) {
    return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
  }
  if (!isValidFactor(parsed.clearcoatFactor) || !isValidFactor(parsed.clearcoatRoughness)) {
    return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
  }
  // Plan 0035 Milestone 3/ADR-0081 widening: sheenColor's three
  // components and sheenRoughness share MaterialFactorOutOfRange too,
  // mirroring clearcoatFactor/clearcoatRoughness's own identical
  // reasoning immediately above -- parseMaterialSource() already
  // guarantees these are only ever non-default for kind == PbrSheen.
  for (float component : parsed.sheenColor) {
    if (!isValidFactor(component)) return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
  }
  if (!isValidFactor(parsed.sheenRoughness)) return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
  // Plan 0035 Milestone 4/ADR-0081 widening: anisotropyFactor uses its
  // own [-1, 1] range check (isValidAnisotropyFactor, above);
  // anisotropyRotation is an unbounded angle in radians, only checked
  // for finiteness -- parseMaterialSource() already guarantees both are
  // only ever non-default for kind == PbrAnisotropic.
  if (!isValidAnisotropyFactor(parsed.anisotropyFactor)) {
    return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
  }
  if (!std::isfinite(parsed.anisotropyRotation)) {
    return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
  }
  // Plan 0041 Milestone 1 (Spec 0041 R2): its own error, because its own
  // range -- parseMaterialSource() already guarantees it is (0, 0, 0) for
  // UnlitTextured/LitTextured.
  for (float component : parsed.emissiveFactor) {
    if (!isValidEmissiveComponent(component)) return ResultT::Err(MaterialCookError::EmissiveFactorOutOfRange);
  }
  // Plan 0042 Milestone 1 (Spec 0042 R1): the cutoff is an ordinary [0, 1]
  // factor, validated whatever the mode (its 0.5 default is in range).
  if (!isValidFactor(parsed.alphaCutoff)) return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
  // Spec 0313 / ADR 0347: PbrTerrainSplat range validation.
  if (parsed.kind == MaterialKind::PbrTerrainSplat) {
    if (macroTintMapAssetId == 0 || layerAlbedoHeightAtlasAssetId == 0 || layerNormalAtlasAssetId == 0 ||
        layerArmAtlasAssetId == 0) {
      return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
    }
    for (float t : parsed.layerTiling) {
      if (!std::isfinite(t) || t <= 0.0f) return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
    }
    if (!std::isfinite(parsed.heightContrast) || parsed.heightContrast < 0.01f || parsed.heightContrast > 1.0f ||
        !isValidFactor(parsed.macroStrength) || !std::isfinite(parsed.normalStrength) ||
        parsed.normalStrength < 0.0f || parsed.normalStrength > 2.0f) {
      return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
    }
  }

  // Spec 0336 / ADR 0370: PbrTerrainSplatArray range validation.
  if (parsed.kind == MaterialKind::PbrTerrainSplatArray) {
    if (macroTintMapAssetId == 0 || layerAlbedoHeightArrayAssetId == 0 || layerNormalArrayAssetId == 0 ||
        layerArmArrayAssetId == 0) {
      return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
    }
    if (parsed.layerCount == 0 || parsed.layerCount > 8u || parsed.slopeLayerIndex >= parsed.layerCount) {
      return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
    }
    for (std::size_t i = 0; i < 4; ++i) {
      const float lo = parsed.layerTiling[i];
      const float hi = parsed.layerTilingHigh[i];
      if (!std::isfinite(lo) || lo <= 0.0f || lo > 65504.0f || !std::isfinite(hi) || hi <= 0.0f || hi > 65504.0f) {
        return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
      }
    }
    if (!std::isfinite(parsed.heightContrast) || parsed.heightContrast < 0.01f || parsed.heightContrast > 1.0f ||
        !isValidFactor(parsed.macroStrength) || !std::isfinite(parsed.normalStrength) ||
        parsed.normalStrength < 0.0f || parsed.normalStrength > 2.0f || !isValidFactor(parsed.antiTileStrength) ||
        !isValidFactor(parsed.slopeTriplanarStrength) || !std::isfinite(parsed.slopeTriplanarThreshold) ||
        parsed.slopeTriplanarThreshold < 0.1f || parsed.slopeTriplanarThreshold > 0.95f) {
      return ResultT::Err(MaterialCookError::MaterialFactorOutOfRange);
    }
  }

  // Step 4: encode + atomic write.
  MaterialAssetData cookedData;
  cookedData.kind = parsed.kind;
  cookedData.textureAsset = textureAssetId;
  cookedData.filter = parsed.filter;
  cookedData.addressMode = parsed.addressMode;
  for (std::size_t i = 0; i < 4; ++i) cookedData.baseColorFactor[i] = parsed.baseColorFactor[i];
  cookedData.metallicFactor = parsed.metallicFactor;
  cookedData.roughnessFactor = parsed.roughnessFactor;
  cookedData.normalMapTexture = normalMapTextureAssetId;
  cookedData.clearcoatFactor = parsed.clearcoatFactor;
  cookedData.clearcoatRoughness = parsed.clearcoatRoughness;
  for (std::size_t i = 0; i < 3; ++i) cookedData.sheenColor[i] = parsed.sheenColor[i];
  cookedData.sheenRoughness = parsed.sheenRoughness;
  cookedData.anisotropyFactor = parsed.anisotropyFactor;
  cookedData.anisotropyRotation = parsed.anisotropyRotation;
  for (std::size_t i = 0; i < 3; ++i) cookedData.emissiveFactor[i] = parsed.emissiveFactor[i];
  cookedData.alphaMode = parsed.alphaMode;
  cookedData.alphaCutoff = parsed.alphaCutoff;
  cookedData.emissiveTexture = emissiveTextureAssetId;
  cookedData.metallicRoughnessMap = packedMap;
  cookedData.occlusionMap = occlusionMap;
  cookedData.mirrorBackfaceNormal =
      parsed.mirrorBackfaceNormal ? MirrorBackfaceSwitch::On : MirrorBackfaceSwitch::Off;
  cookedData.macroTintMap = macroTintMapAssetId;
  cookedData.layerAlbedoHeightAtlas = layerAlbedoHeightAtlasAssetId;
  cookedData.layerNormalAtlas = layerNormalAtlasAssetId;
  cookedData.layerArmAtlas = layerArmAtlasAssetId;
  for (std::size_t i = 0; i < 4; ++i) cookedData.layerTiling[i] = parsed.layerTiling[i];
  cookedData.heightContrast = parsed.heightContrast;
  cookedData.macroStrength = parsed.macroStrength;
  cookedData.normalStrength = parsed.normalStrength;
  cookedData.tilingSpace = parsed.tilingSpace;
  cookedData.splatWeightMap1 = splatWeightMap1AssetId;
  cookedData.layerAlbedoHeightArray = layerAlbedoHeightArrayAssetId;
  cookedData.layerNormalArray = layerNormalArrayAssetId;
  cookedData.layerArmArray = layerArmArrayAssetId;
  for (std::size_t i = 0; i < 4; ++i) cookedData.layerTilingHigh[i] = parsed.layerTilingHigh[i];
  cookedData.layerCount = parsed.layerCount;
  cookedData.antiTileStrength = parsed.antiTileStrength;
  cookedData.slopeTriplanarStrength = parsed.slopeTriplanarStrength;
  cookedData.slopeTriplanarThreshold = parsed.slopeTriplanarThreshold;
  cookedData.slopeLayerIndex = parsed.slopeLayerIndex;
  const std::vector<std::byte> artifactBytes = encodeMaterialArtifact(cookedData);

  MaterialMetadata metadata;
  metadata.assetGuid = assetGuid;
  metadata.assetId = selfAssetId;
  metadata.sourceLogicalPath = normalizedSelfPath;
  metadata.kind = parsed.kind;
  metadata.textureAsset = textureAssetId;
  for (std::size_t i = 0; i < 4; ++i) metadata.baseColorFactor[i] = parsed.baseColorFactor[i];
  metadata.metallicFactor = parsed.metallicFactor;
  metadata.roughnessFactor = parsed.roughnessFactor;
  metadata.normalMapTexture = normalMapTextureAssetId;
  metadata.clearcoatFactor = parsed.clearcoatFactor;
  metadata.clearcoatRoughness = parsed.clearcoatRoughness;
  for (std::size_t i = 0; i < 3; ++i) metadata.sheenColor[i] = parsed.sheenColor[i];
  metadata.sheenRoughness = parsed.sheenRoughness;
  metadata.anisotropyFactor = parsed.anisotropyFactor;
  metadata.anisotropyRotation = parsed.anisotropyRotation;
  for (std::size_t i = 0; i < 3; ++i) metadata.emissiveFactor[i] = parsed.emissiveFactor[i];
  metadata.alphaMode = parsed.alphaMode;
  metadata.alphaCutoff = parsed.alphaCutoff;
  metadata.emissiveTexture = emissiveTextureAssetId;
  metadata.metallicRoughnessMap = packedMap;
  metadata.occlusionMap = occlusionMap;
  metadata.mirrorBackfaceNormal = parsed.mirrorBackfaceNormal;
  metadata.macroTintMap = macroTintMapAssetId;
  metadata.layerAlbedoHeightAtlas = layerAlbedoHeightAtlasAssetId;
  metadata.layerNormalAtlas = layerNormalAtlasAssetId;
  metadata.layerArmAtlas = layerArmAtlasAssetId;
  for (std::size_t i = 0; i < 4; ++i) metadata.layerTiling[i] = parsed.layerTiling[i];
  metadata.heightContrast = parsed.heightContrast;
  metadata.macroStrength = parsed.macroStrength;
  metadata.normalStrength = parsed.normalStrength;
  metadata.tilingSpace = parsed.tilingSpace;
  metadata.splatWeightMap1 = splatWeightMap1AssetId;
  metadata.layerAlbedoHeightArray = layerAlbedoHeightArrayAssetId;
  metadata.layerNormalArray = layerNormalArrayAssetId;
  metadata.layerArmArray = layerArmArrayAssetId;
  for (std::size_t i = 0; i < 4; ++i) metadata.layerTilingHigh[i] = parsed.layerTilingHigh[i];
  metadata.layerCount = parsed.layerCount;
  metadata.antiTileStrength = parsed.antiTileStrength;
  metadata.slopeTriplanarStrength = parsed.slopeTriplanarStrength;
  metadata.slopeTriplanarThreshold = parsed.slopeTriplanarThreshold;
  metadata.slopeLayerIndex = parsed.slopeLayerIndex;
  const std::string metadataText = serializeMaterialMetadata(metadata);

  if (!writeBytesAtomically(artifactOutputPath, reinterpret_cast<const char*>(artifactBytes.data()),
                             artifactBytes.size())) {
    return ResultT::Err(MaterialCookError::AtomicWriteFailed);
  }
  if (!writeTextAtomically(metadataOutputPath, metadataText)) {
    return ResultT::Err(MaterialCookError::AtomicWriteFailed);
  }

  return ResultT::Ok(std::monostate{});
}

}  // namespace atlantis::asset_system
