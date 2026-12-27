#include <atlantis/asset_system/material_artifact.h>

#include <array>
#include <bit>
#include <cmath>

namespace atlantis::asset_system {

namespace {

constexpr std::array<char, 8> kMagic = {'A', 'T', 'L', 'M', 'A', 'T', '\0', '\0'};

void appendU32LE(std::vector<std::byte>& out, std::uint32_t value) {
  for (std::size_t i = 0; i < 4; ++i) out.push_back(static_cast<std::byte>((value >> (8 * i)) & 0xFFU));
}

void appendU64LE(std::vector<std::byte>& out, std::uint64_t value) {
  for (std::size_t i = 0; i < 8; ++i) out.push_back(static_cast<std::byte>((value >> (8 * i)) & 0xFFU));
}

// Reinterprets the IEEE-754 bit pattern via std::bit_cast (same-size,
// same-machine reinterpretation, numerically correct regardless of host
// endianness), then serializes that pattern via the identical shift/mask
// routine every other integer field already uses -- never a memcpy of
// the float itself. Matches mesh_artifact.cpp's own identical
// appendFloatLE()/readFloatLE() precedent exactly.
void appendFloatLE(std::vector<std::byte>& out, float value) { appendU32LE(out, std::bit_cast<std::uint32_t>(value)); }

[[nodiscard]] std::uint32_t readU32LE(const std::byte* bytes) {
  std::uint32_t value = 0;
  for (std::size_t i = 0; i < 4; ++i) value |= static_cast<std::uint32_t>(bytes[i]) << (8 * i);
  return value;
}

[[nodiscard]] std::uint64_t readU64LE(const std::byte* bytes) {
  std::uint64_t value = 0;
  for (std::size_t i = 0; i < 8; ++i) value |= static_cast<std::uint64_t>(bytes[i]) << (8 * i);
  return value;
}

[[nodiscard]] float readFloatLE(const std::byte* bytes) { return std::bit_cast<float>(readU32LE(bytes)); }

[[nodiscard]] std::uint32_t kindToField(MaterialKind kind) {
  switch (kind) {
    case MaterialKind::UnlitTextured:
      return 0;
    case MaterialKind::LitTextured:
      return 1;
    case MaterialKind::PbrDirectLit:
      return 2;
    case MaterialKind::PbrClearcoat:
      return 3;
    case MaterialKind::PbrSheen:
      return 4;
    case MaterialKind::PbrAnisotropic:
      return 5;
    case MaterialKind::PbrTerrainSplat:
      return 6;
    case MaterialKind::PbrTerrainSplatArray:
      return 7;
  }
  return 0;
}

[[nodiscard]] std::uint32_t alphaModeToField(MaterialAlphaMode alphaMode) {
  switch (alphaMode) {
    case MaterialAlphaMode::Opaque:
      return 0;
    case MaterialAlphaMode::Mask:
      return 1;
    case MaterialAlphaMode::Blend:
      return 2;
    case MaterialAlphaMode::Additive:
      return 3;
  }
  return 0;
}

[[nodiscard]] std::uint32_t filterToField(MaterialSamplerFilter filter) {
  switch (filter) {
    case MaterialSamplerFilter::Nearest:
      return 0;
    case MaterialSamplerFilter::Linear:
      return 1;
  }
  return 1;
}

[[nodiscard]] std::uint32_t addressModeToField(MaterialSamplerAddressMode addressMode) {
  switch (addressMode) {
    case MaterialSamplerAddressMode::Repeat:
      return 0;
    case MaterialSamplerAddressMode::ClampToEdge:
      return 1;
  }
  return 0;
}

}  // namespace

std::vector<std::byte> encodeMaterialArtifact(MaterialKind kind, AssetId textureAsset, MaterialSamplerFilter filter,
                                               MaterialSamplerAddressMode addressMode,
                                               const float (&baseColorFactor)[4], float metallicFactor,
                                               float roughnessFactor, AssetId normalMapTexture,
                                               float clearcoatFactor, float clearcoatRoughness,
                                               const float (&sheenColor)[3], float sheenRoughness,
                                               float anisotropyFactor, float anisotropyRotation,
                                               const float (&emissiveFactor)[3], MaterialAlphaMode alphaMode,
                                               float alphaCutoff, AssetId emissiveTexture, AssetId metallicRoughnessMap,
                                               AssetId occlusionMap, bool mirrorBackfaceNormal, AssetId macroTintMap,
                                               AssetId layerAlbedoHeightAtlas, AssetId layerNormalAtlas,
                                               AssetId layerArmAtlas, const float (&layerTiling)[4],
                                               float heightContrast, float macroStrength, float normalStrength,
                                               MaterialTerrainTilingSpace tilingSpace) {
  std::vector<std::byte> out;
  const bool terrainSplat = kind == MaterialKind::PbrTerrainSplat;
  const bool mappedMirror = !terrainSplat && mirrorBackfaceNormal && (metallicRoughnessMap || occlusionMap);
  const bool combined = !terrainSplat && !mappedMirror && occlusionMap && (normalMapTexture || metallicRoughnessMap);
  out.reserve(terrainSplat
                  ? kTerrainSplatMaterialArtifactSizeBytes
                  : kMaterialArtifactHeaderSizeBytes +
                        (mappedMirror
                             ? (sizeof(AssetId) * 2 + sizeof(std::uint32_t))
                             : mirrorBackfaceNormal
                                   ? sizeof(std::uint32_t)
                                   : sizeof(AssetId) * (combined ? 2 : (metallicRoughnessMap || occlusionMap ? 1 : 0))));

  for (char c : kMagic) out.push_back(static_cast<std::byte>(c));
  appendU32LE(out, terrainSplat ? kTerrainSplatMaterialArtifactSchemaVersion
      : mappedMirror ? kMappedMirrorMaterialArtifactSchemaVersion
      : mirrorBackfaceNormal ? kMirrorMaterialArtifactSchemaVersion
      : combined ? kCombinedMaterialArtifactSchemaVersion
      : occlusionMap ? kOcclusionMaterialArtifactSchemaVersion
      : metallicRoughnessMap ? kMappedMaterialArtifactSchemaVersion
      : kMaterialArtifactSchemaVersion);
  appendU32LE(out, kindToField(kind));
  appendU64LE(out, textureAsset);
  appendU32LE(out, filterToField(filter));
  appendU32LE(out, addressModeToField(addressMode));
  for (float component : baseColorFactor) appendFloatLE(out, component);
  appendFloatLE(out, metallicFactor);
  appendFloatLE(out, roughnessFactor);
  appendU64LE(out, normalMapTexture);
  appendFloatLE(out, clearcoatFactor);
  appendFloatLE(out, clearcoatRoughness);
  for (float component : sheenColor) appendFloatLE(out, component);
  appendFloatLE(out, sheenRoughness);
  appendFloatLE(out, anisotropyFactor);
  appendFloatLE(out, anisotropyRotation);
  for (float component : emissiveFactor) appendFloatLE(out, component);
  appendU32LE(out, alphaModeToField(alphaMode));
  appendFloatLE(out, alphaCutoff);
  appendU64LE(out, emissiveTexture);
  if (terrainSplat) {
    appendU64LE(out, macroTintMap);
    appendU64LE(out, layerAlbedoHeightAtlas);
    appendU64LE(out, layerNormalAtlas);
    appendU64LE(out, layerArmAtlas);
    for (float t : layerTiling) appendFloatLE(out, t);
    appendFloatLE(out, heightContrast);
    appendFloatLE(out, macroStrength);
    appendFloatLE(out, normalStrength);
    appendU32LE(out, static_cast<std::uint32_t>(tilingSpace));
  } else if (mappedMirror) {
    appendU64LE(out, metallicRoughnessMap);
    appendU64LE(out, occlusionMap);
    appendU32LE(out, 1);
  } else {
    if (combined) appendU64LE(out, metallicRoughnessMap);
    if (occlusionMap) appendU64LE(out, occlusionMap);
    else if (metallicRoughnessMap) appendU64LE(out, metallicRoughnessMap);

    if (mirrorBackfaceNormal) appendU32LE(out, 1);
  }
  return out;
}

std::vector<std::byte> encodeMaterialArtifact(const MaterialAssetData& data) {
  if (data.kind != MaterialKind::PbrTerrainSplatArray) {
    return encodeMaterialArtifact(
        data.kind, data.textureAsset, data.filter, data.addressMode, data.baseColorFactor, data.metallicFactor,
        data.roughnessFactor, data.normalMapTexture, data.clearcoatFactor, data.clearcoatRoughness, data.sheenColor,
        data.sheenRoughness, data.anisotropyFactor, data.anisotropyRotation, data.emissiveFactor, data.alphaMode,
        data.alphaCutoff, data.emissiveTexture, data.metallicRoughnessMap, data.occlusionMap,
        data.mirrorBackfaceNormal == MirrorBackfaceSwitch::On, data.macroTintMap, data.layerAlbedoHeightAtlas,
        data.layerNormalAtlas, data.layerArmAtlas, data.layerTiling, data.heightContrast, data.macroStrength,
        data.normalStrength, data.tilingSpace);
  }
  std::vector<std::byte> out;
  out.reserve(kTerrainSplatArrayMaterialArtifactSizeBytes);
  for (char c : kMagic) out.push_back(static_cast<std::byte>(c));
  appendU32LE(out, kTerrainSplatArrayMaterialArtifactSchemaVersion);
  appendU32LE(out, kindToField(data.kind));
  appendU64LE(out, data.textureAsset);
  appendU32LE(out, filterToField(data.filter));
  appendU32LE(out, addressModeToField(data.addressMode));
  for (float component : data.baseColorFactor) appendFloatLE(out, component);
  appendFloatLE(out, data.metallicFactor);
  appendFloatLE(out, data.roughnessFactor);
  appendU64LE(out, data.normalMapTexture);
  appendFloatLE(out, data.clearcoatFactor);
  appendFloatLE(out, data.clearcoatRoughness);
  for (float component : data.sheenColor) appendFloatLE(out, component);
  appendFloatLE(out, data.sheenRoughness);
  appendFloatLE(out, data.anisotropyFactor);
  appendFloatLE(out, data.anisotropyRotation);
  for (float component : data.emissiveFactor) appendFloatLE(out, component);
  appendU32LE(out, alphaModeToField(data.alphaMode));
  appendFloatLE(out, data.alphaCutoff);
  appendU64LE(out, data.emissiveTexture);
  // Trailing 108 B tail for schema 16 (total 232 B).
  appendU64LE(out, data.splatWeightMap1);
  appendU64LE(out, data.macroTintMap);
  appendU64LE(out, data.layerAlbedoHeightArray);
  appendU64LE(out, data.layerNormalArray);
  appendU64LE(out, data.layerArmArray);
  for (float t : data.layerTiling) appendFloatLE(out, t);
  for (float t : data.layerTilingHigh) appendFloatLE(out, t);
  appendFloatLE(out, data.heightContrast);
  appendFloatLE(out, data.macroStrength);
  appendFloatLE(out, data.normalStrength);
  appendFloatLE(out, data.antiTileStrength);
  appendFloatLE(out, data.slopeTriplanarStrength);
  appendFloatLE(out, data.slopeTriplanarThreshold);
  appendU32LE(out, static_cast<std::uint32_t>(data.layerCount));
  appendU32LE(out, static_cast<std::uint32_t>(data.slopeLayerIndex));
  appendU32LE(out, static_cast<std::uint32_t>(data.tilingSpace));
  return out;
}

atlantis::Result<DecodedMaterialArtifact, MaterialArtifactDecodeError> decodeMaterialArtifact(
    const std::vector<std::byte>& bytes) {
  using ResultT = atlantis::Result<DecodedMaterialArtifact, MaterialArtifactDecodeError>;

  if (bytes.size() < kMaterialArtifactHeaderSizeBytes) {
    return ResultT::Err(MaterialArtifactDecodeError::TruncatedHeader);
  }

  for (std::size_t i = 0; i < kMagic.size(); ++i) {
    if (bytes[i] != static_cast<std::byte>(kMagic[i])) return ResultT::Err(MaterialArtifactDecodeError::BadMagic);
  }

  const std::uint32_t schemaVersion = readU32LE(bytes.data() + 8);
  const bool mapped = schemaVersion == kMappedMaterialArtifactSchemaVersion;
  const bool occluded = schemaVersion == kOcclusionMaterialArtifactSchemaVersion;
  const bool combined = schemaVersion == kCombinedMaterialArtifactSchemaVersion;
  const bool mirror = schemaVersion == kMirrorMaterialArtifactSchemaVersion;
  const bool mappedMirror = schemaVersion == kMappedMirrorMaterialArtifactSchemaVersion;
  const bool terrainSplat = schemaVersion == kTerrainSplatMaterialArtifactSchemaVersion;
  const bool terrainSplatArray = schemaVersion == kTerrainSplatArrayMaterialArtifactSchemaVersion;
  if (!mapped && !occluded && !combined && !mirror && !mappedMirror && !terrainSplat && !terrainSplatArray &&
      schemaVersion != kMaterialArtifactSchemaVersion) {
    return ResultT::Err(MaterialArtifactDecodeError::UnsupportedSchemaVersion);
  }

  const auto expectedSize = terrainSplatArray
      ? kTerrainSplatArrayMaterialArtifactSizeBytes
      : terrainSplat
            ? kTerrainSplatMaterialArtifactSizeBytes
            : kMaterialArtifactHeaderSizeBytes +
                  (mappedMirror ? (sizeof(AssetId) * 2 + sizeof(std::uint32_t))
                                : mirror ? sizeof(std::uint32_t)
                                         : sizeof(AssetId) * (combined ? 2 : (mapped || occluded ? 1 : 0)));
  if (bytes.size() != expectedSize)
    return ResultT::Err(bytes.size() < expectedSize ? MaterialArtifactDecodeError::TruncatedHeader
                                                    : MaterialArtifactDecodeError::UnexpectedSize);

  DecodedMaterialArtifact decoded;
  decoded.schemaVersion = schemaVersion;

  const std::uint32_t kindField = readU32LE(bytes.data() + 12);
  if (kindField == 0) {
    decoded.kind = MaterialKind::UnlitTextured;
  } else if (kindField == 1) {
    decoded.kind = MaterialKind::LitTextured;
  } else if (kindField == 2) {
    decoded.kind = MaterialKind::PbrDirectLit;
  } else if (kindField == 3) {
    decoded.kind = MaterialKind::PbrClearcoat;
  } else if (kindField == 4) {
    decoded.kind = MaterialKind::PbrSheen;
  } else if (kindField == 5) {
    decoded.kind = MaterialKind::PbrAnisotropic;
  } else if (kindField == 6) {
    decoded.kind = MaterialKind::PbrTerrainSplat;
  } else if (kindField == 7) {
    decoded.kind = MaterialKind::PbrTerrainSplatArray;
  } else {
    return ResultT::Err(MaterialArtifactDecodeError::UnknownMaterialKind);
  }

  decoded.textureAsset = readU64LE(bytes.data() + 16);

  const std::uint32_t filterField = readU32LE(bytes.data() + 24);
  if (filterField == 0) {
    decoded.filter = MaterialSamplerFilter::Nearest;
  } else if (filterField == 1) {
    decoded.filter = MaterialSamplerFilter::Linear;
  } else {
    return ResultT::Err(MaterialArtifactDecodeError::UnknownFilter);
  }

  const std::uint32_t addressModeField = readU32LE(bytes.data() + 28);
  if (addressModeField == 0) {
    decoded.addressMode = MaterialSamplerAddressMode::Repeat;
  } else if (addressModeField == 1) {
    decoded.addressMode = MaterialSamplerAddressMode::ClampToEdge;
  } else {
    return ResultT::Err(MaterialArtifactDecodeError::UnknownAddressMode);
  }

  // Plan 0023 Milestone 1 (ADR-0066 item 5): independently re-validated
  // here against the artifact's own decoded bytes, never trusted from a
  // well-formed cooker output alone -- mirrors cookMaterial()'s own
  // identical cook-time check.
  for (std::size_t i = 0; i < 4; ++i) {
    const float component = readFloatLE(bytes.data() + 32 + (i * 4));
    if (!std::isfinite(component) || component < 0.0f || component > 1.0f) {
      return ResultT::Err(MaterialArtifactDecodeError::BaseColorFactorOutOfRange);
    }
    decoded.baseColorFactor[i] = component;
  }

  const float metallicFactor = readFloatLE(bytes.data() + 48);
  if (!std::isfinite(metallicFactor) || metallicFactor < 0.0f || metallicFactor > 1.0f) {
    return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
  }
  decoded.metallicFactor = metallicFactor;

  const float roughnessFactor = readFloatLE(bytes.data() + 52);
  if (!std::isfinite(roughnessFactor) || roughnessFactor < 0.0f || roughnessFactor > 1.0f) {
    return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
  }
  decoded.roughnessFactor = roughnessFactor;

  // Plan 0029 Section P6/ADR-0074 Section 1: no range check -- `0`
  // (none) is the established convention, same as textureAsset above.
  decoded.normalMapTexture = readU64LE(bytes.data() + 56);

  // Plan 0035 Milestone 2 (ADR-0081): independently re-validated here
  // against the artifact's own decoded bytes, mirroring
  // baseColorFactor/metallicFactor/roughnessFactor's own identical
  // discipline above -- never trusted from a well-formed cooker output
  // alone.
  const float clearcoatFactor = readFloatLE(bytes.data() + 64);
  if (!std::isfinite(clearcoatFactor) || clearcoatFactor < 0.0f || clearcoatFactor > 1.0f) {
    return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
  }
  decoded.clearcoatFactor = clearcoatFactor;

  const float clearcoatRoughness = readFloatLE(bytes.data() + 68);
  if (!std::isfinite(clearcoatRoughness) || clearcoatRoughness < 0.0f || clearcoatRoughness > 1.0f) {
    return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
  }
  decoded.clearcoatRoughness = clearcoatRoughness;

  // Plan 0035 Milestone 3 (ADR-0081): independently re-validated here
  // against the artifact's own decoded bytes, mirroring
  // clearcoatFactor/clearcoatRoughness's own identical discipline
  // immediately above -- never trusted from a well-formed cooker output
  // alone.
  for (std::size_t i = 0; i < 3; ++i) {
    const float component = readFloatLE(bytes.data() + 72 + (i * 4));
    if (!std::isfinite(component) || component < 0.0f || component > 1.0f) {
      return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
    }
    decoded.sheenColor[i] = component;
  }

  const float sheenRoughness = readFloatLE(bytes.data() + 84);
  if (!std::isfinite(sheenRoughness) || sheenRoughness < 0.0f || sheenRoughness > 1.0f) {
    return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
  }
  decoded.sheenRoughness = sheenRoughness;

  // Plan 0035 Milestone 4 (ADR-0081): independently re-validated here
  // against the artifact's own decoded bytes, mirroring
  // sheenColor/sheenRoughness's own identical discipline immediately
  // above -- never trusted from a well-formed cooker output alone.
  // anisotropyFactor's own valid range is [-1, 1] (Spec 0035's own field
  // definition), NOT [0, 1] like every other factor in this artifact --
  // a real, deliberate difference, not an oversight.
  const float anisotropyFactor = readFloatLE(bytes.data() + 88);
  if (!std::isfinite(anisotropyFactor) || anisotropyFactor < -1.0f || anisotropyFactor > 1.0f) {
    return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
  }
  decoded.anisotropyFactor = anisotropyFactor;

  // anisotropyRotation is an angle in radians -- no fixed valid range
  // (every real value is a legal rotation), only finiteness is checked,
  // unlike every other factor in this artifact.
  const float anisotropyRotation = readFloatLE(bytes.data() + 92);
  if (!std::isfinite(anisotropyRotation)) {
    return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
  }
  decoded.anisotropyRotation = anisotropyRotation;

  // Plan 0041 Milestone 1 (ADR-0089 Decision 2): independently re-validated
  // against the decoded bytes, like every field above -- but against its
  // own [0, 65504] range, not [0, 1].
  for (std::size_t i = 0; i < 3; ++i) {
    const float component = readFloatLE(bytes.data() + 96 + (i * 4));
    if (!std::isfinite(component) || component < 0.0f || component > 65504.0f) {
      return ResultT::Err(MaterialArtifactDecodeError::EmissiveFactorOutOfRange);
    }
    decoded.emissiveFactor[i] = component;
  }

  // Plan 0042 Milestone 1 (ADR-0090 Decision 4): the mode byte is a closed
  // enumerator, like kind; the cutoff is re-validated against [0, 1], the
  // cook-time factor range.
  const std::uint32_t alphaModeField = readU32LE(bytes.data() + 108);
  if (alphaModeField == 0) {
    decoded.alphaMode = MaterialAlphaMode::Opaque;
  } else if (alphaModeField == 1) {
    decoded.alphaMode = MaterialAlphaMode::Mask;
  } else if (alphaModeField == 2) {
    decoded.alphaMode = MaterialAlphaMode::Blend;
  } else if (alphaModeField == 3) {
    decoded.alphaMode = MaterialAlphaMode::Additive;
  } else {
    return ResultT::Err(MaterialArtifactDecodeError::UnknownAlphaMode);
  }

  const float alphaCutoff = readFloatLE(bytes.data() + 112);
  if (!std::isfinite(alphaCutoff) || alphaCutoff < 0.0f || alphaCutoff > 1.0f) {
    return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
  }
  decoded.alphaCutoff = alphaCutoff;

  // Plan 0046 Milestone 1 (ADR-0096): no range check -- `0` (none), the
  // normalMapTexture convention.
  decoded.emissiveTexture = readU64LE(bytes.data() + 116);
  if (mapped || occluded || combined) {
    const auto map = readU64LE(bytes.data() + kMaterialArtifactHeaderSizeBytes);
    if (mapped || combined) decoded.metallicRoughnessMap = map;
    if (occluded) decoded.occlusionMap = map;
    if (combined) decoded.occlusionMap = readU64LE(bytes.data() + kMaterialArtifactHeaderSizeBytes + sizeof(AssetId));
    if ((mapped && !map) || (occluded && (!map || decoded.normalMapTexture)) ||
        (combined && (!decoded.occlusionMap || (!map && !decoded.normalMapTexture))) ||
        decoded.kind != MaterialKind::PbrDirectLit ||
        (decoded.alphaMode != MaterialAlphaMode::Opaque && decoded.alphaMode != MaterialAlphaMode::Mask) ||
        (decoded.alphaMode == MaterialAlphaMode::Opaque && decoded.alphaCutoff != 0.5f))
      return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
  }

  if (mirror) {
    if (readU32LE(bytes.data() + kMaterialArtifactHeaderSizeBytes) != 1 ||
        decoded.kind != MaterialKind::PbrDirectLit || decoded.alphaMode != MaterialAlphaMode::Mask ||
        !decoded.normalMapTexture || decoded.clearcoatFactor != 0 || decoded.clearcoatRoughness != 0 ||
        decoded.sheenColor[0] != 0 || decoded.sheenColor[1] != 0 || decoded.sheenColor[2] != 0 ||
        decoded.sheenRoughness != 0 || decoded.anisotropyFactor != 0 || decoded.anisotropyRotation != 0)
      return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
    decoded.mirrorBackfaceNormal = true;
  }

  if (mappedMirror) {
    decoded.metallicRoughnessMap = readU64LE(bytes.data() + kMaterialArtifactHeaderSizeBytes);
    decoded.occlusionMap = readU64LE(bytes.data() + kMaterialArtifactHeaderSizeBytes + sizeof(AssetId));
    const std::uint32_t mirrorFlag = readU32LE(bytes.data() + kMaterialArtifactHeaderSizeBytes + sizeof(AssetId) * 2);
    if (mirrorFlag != 1 || (!decoded.metallicRoughnessMap && !decoded.occlusionMap) ||
        decoded.kind != MaterialKind::PbrDirectLit || decoded.alphaMode != MaterialAlphaMode::Mask ||
        !decoded.normalMapTexture || decoded.clearcoatFactor != 0 || decoded.clearcoatRoughness != 0 ||
        decoded.sheenColor[0] != 0 || decoded.sheenColor[1] != 0 || decoded.sheenColor[2] != 0 ||
        decoded.sheenRoughness != 0 || decoded.anisotropyFactor != 0 || decoded.anisotropyRotation != 0)
      return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
    decoded.mirrorBackfaceNormal = true;
  }
  if (terrainSplat) {
    if (decoded.kind != MaterialKind::PbrTerrainSplat || decoded.alphaMode != MaterialAlphaMode::Opaque ||
        decoded.textureAsset == 0 || decoded.normalMapTexture != 0 || decoded.emissiveTexture != 0 ||
        decoded.clearcoatFactor != 0.0f || decoded.clearcoatRoughness != 0.0f || decoded.sheenColor[0] != 0.0f ||
        decoded.sheenColor[1] != 0.0f || decoded.sheenColor[2] != 0.0f || decoded.sheenRoughness != 0.0f ||
        decoded.anisotropyFactor != 0.0f || decoded.anisotropyRotation != 0.0f) {
      return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
    }
    const std::byte* tail = bytes.data() + kMaterialArtifactHeaderSizeBytes;
    decoded.macroTintMap = readU64LE(tail + 0);
    decoded.layerAlbedoHeightAtlas = readU64LE(tail + 8);
    decoded.layerNormalAtlas = readU64LE(tail + 16);
    decoded.layerArmAtlas = readU64LE(tail + 24);
    if (decoded.macroTintMap == 0 || decoded.layerAlbedoHeightAtlas == 0 || decoded.layerNormalAtlas == 0 ||
        decoded.layerArmAtlas == 0) {
      return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
    }
    for (std::size_t i = 0; i < 4; ++i) {
      const float t = readFloatLE(tail + 32 + i * 4);
      if (!std::isfinite(t) || t <= 0.0f) return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
      decoded.layerTiling[i] = t;
    }
    const float heightContrast = readFloatLE(tail + 48);
    const float macroStrength = readFloatLE(tail + 52);
    const float normalStrength = readFloatLE(tail + 56);
    const std::uint32_t tilingSpaceField = readU32LE(tail + 60);
    if (!std::isfinite(heightContrast) || heightContrast < 0.01f || heightContrast > 1.0f ||
        !std::isfinite(macroStrength) || macroStrength < 0.0f || macroStrength > 1.0f ||
        !std::isfinite(normalStrength) || normalStrength < 0.0f || normalStrength > 2.0f || tilingSpaceField > 1u) {
      return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
    }
    decoded.heightContrast = heightContrast;
    decoded.macroStrength = macroStrength;
    decoded.normalStrength = normalStrength;
    decoded.tilingSpace =
        tilingSpaceField == 1u ? MaterialTerrainTilingSpace::MeshUv : MaterialTerrainTilingSpace::WorldXz;
  } else if (terrainSplatArray) {
    if (decoded.kind != MaterialKind::PbrTerrainSplatArray || decoded.alphaMode != MaterialAlphaMode::Opaque ||
        decoded.textureAsset == 0 || decoded.normalMapTexture != 0 || decoded.emissiveTexture != 0 ||
        decoded.clearcoatFactor != 0.0f || decoded.clearcoatRoughness != 0.0f || decoded.sheenColor[0] != 0.0f ||
        decoded.sheenColor[1] != 0.0f || decoded.sheenColor[2] != 0.0f || decoded.sheenRoughness != 0.0f ||
        decoded.anisotropyFactor != 0.0f || decoded.anisotropyRotation != 0.0f) {
      return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
    }
    const std::byte* tail = bytes.data() + kMaterialArtifactHeaderSizeBytes;
    decoded.splatWeightMap1 = readU64LE(tail + 0);
    decoded.macroTintMap = readU64LE(tail + 8);
    decoded.layerAlbedoHeightArray = readU64LE(tail + 16);
    decoded.layerNormalArray = readU64LE(tail + 24);
    decoded.layerArmArray = readU64LE(tail + 32);
    if (decoded.macroTintMap == 0 || decoded.layerAlbedoHeightArray == 0 || decoded.layerNormalArray == 0 ||
        decoded.layerArmArray == 0) {
      return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
    }
    for (std::size_t i = 0; i < 4; ++i) {
      const float lo = readFloatLE(tail + 40 + i * 4);
      const float hi = readFloatLE(tail + 56 + i * 4);
      if (!std::isfinite(lo) || lo <= 0.0f || lo > 65504.0f || !std::isfinite(hi) || hi <= 0.0f || hi > 65504.0f) {
        return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
      }
      decoded.layerTiling[i] = lo;
      decoded.layerTilingHigh[i] = hi;
    }
    const float heightContrast = readFloatLE(tail + 72);
    const float macroStrength = readFloatLE(tail + 76);
    const float normalStrength = readFloatLE(tail + 80);
    const float antiTileStrength = readFloatLE(tail + 84);
    const float slopeTriplanarStrength = readFloatLE(tail + 88);
    const float slopeTriplanarThreshold = readFloatLE(tail + 92);
    const std::uint32_t layerCount = readU32LE(tail + 96);
    const std::uint32_t slopeLayerIndex = readU32LE(tail + 100);
    const std::uint32_t tilingSpaceField = readU32LE(tail + 104);
    if (!std::isfinite(heightContrast) || heightContrast < 0.01f || heightContrast > 1.0f ||
        !std::isfinite(macroStrength) || macroStrength < 0.0f || macroStrength > 1.0f ||
        !std::isfinite(normalStrength) || normalStrength < 0.0f || normalStrength > 2.0f ||
        !std::isfinite(antiTileStrength) || antiTileStrength < 0.0f || antiTileStrength > 1.0f ||
        !std::isfinite(slopeTriplanarStrength) || slopeTriplanarStrength < 0.0f || slopeTriplanarStrength > 1.0f ||
        !std::isfinite(slopeTriplanarThreshold) || slopeTriplanarThreshold < 0.1f || slopeTriplanarThreshold > 0.95f ||
        layerCount == 0 || layerCount > 8u || slopeLayerIndex >= layerCount || tilingSpaceField > 1u) {
      return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
    }
    decoded.heightContrast = heightContrast;
    decoded.macroStrength = macroStrength;
    decoded.normalStrength = normalStrength;
    decoded.antiTileStrength = antiTileStrength;
    decoded.slopeTriplanarStrength = slopeTriplanarStrength;
    decoded.slopeTriplanarThreshold = slopeTriplanarThreshold;
    decoded.layerCount = layerCount;
    decoded.slopeLayerIndex = slopeLayerIndex;
    decoded.tilingSpace =
        tilingSpaceField == 1u ? MaterialTerrainTilingSpace::MeshUv : MaterialTerrainTilingSpace::WorldXz;
  } else if (decoded.kind == MaterialKind::PbrTerrainSplat || decoded.kind == MaterialKind::PbrTerrainSplatArray) {
    return ResultT::Err(MaterialArtifactDecodeError::MaterialFactorOutOfRange);
  }
  return ResultT::Ok(std::move(decoded));
}

}  // namespace atlantis::asset_system
