#pragma once

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/errors.h>
#include <atlantis/asset_system/material_types.h>
#include <atlantis/result.h>

#include <cstddef>
#include <cstdint>
#include <vector>

namespace atlantis::asset_system {

// Plan 0018 Section P3, widened by Plan 0023 Milestone 1, Plan 0029
// Section P6/ADR-0074 Section 1, Plan 0035 Milestone 2/ADR-0081, Plan
// 0035 Milestone 3/ADR-0081, and Plan 0035 Milestone 4/ADR-0081: the
// runtime material artifact's binary layout -- a fixed 96-byte record
// (magic, schema_version, kind, texture_asset_id, filter, address_mode,
// base_color_factor, metallic_factor, roughness_factor,
// normal_map_texture_asset_id, clearcoat_factor, clearcoat_roughness,
// sheen_color, sheen_roughness, anisotropy_factor, anisotropy_rotation),
// unconditionally little-endian regardless of host endianness. Every
// multi-byte field is assembled byte-by-byte via explicit shift/mask
// (floats via std::bit_cast to their own IEEE-754 bit pattern first,
// then the same shift/mask routine), matching every other artifact
// file's own discipline exactly -- this format never memcpy's a C++
// struct, its padding, or its native representation. Exact byte table
// (ADR-0066 item 3, extended by ADR-0074 Section 1, extended by
// ADR-0081 three times): magic(0,8) schema_version(8,4) kind(12,4)
// texture_asset(16,8) filter(24,4) address_mode(28,4)
// base_color_factor(32,16) metallic_factor(48,4) roughness_factor(52,4)
// normal_map_texture_asset_id(56,8) clearcoat_factor(64,4)
// clearcoat_roughness(68,4) sheen_color(72,12) sheen_roughness(84,4)
// anisotropy_factor(88,4) anisotropy_rotation(92,4) emissive_factor(96,12)
// alpha_mode(108,4) alpha_cutoff(112,4) emissive_texture_asset_id(116,8)
// -- total 124, a provable sum (116 existing + 8, Plan 0046 Milestone 1),
// never a struct with implicit padding. alpha_mode is a uint32 enumerator (kind's own encoding shape):
// 0 Opaque, 1 Mask, 2 Blend, 3 Additive (Spec 0261 / ADR 0298 D1).
//
// Unlike the mesh artifact, this format embeds no AssetId of its own --
// loadMaterialAsset()'s own self-consistency check is entirely
// metadata-side (metadata's own asset_id vs. source_logical_path), the
// exact precedent the texture artifact already establishes (Plan 0018
// Section P3's own closure of Spec 0018 D6's open embedding question).
//
// Unlike the texture artifact, this format has NO variable-length
// payload -- the entire record is a fixed 124 bytes for schema version 9,
// so decodeMaterialArtifact() rejects any size other than exactly 124
// bytes (UnexpectedSize), not merely "too small" (TruncatedHeader) --
// including a real, old, 116-byte schema-version-8 (or 108-byte
// schema-version-7, or 96-byte
// schema-version-6, or 88-byte
// schema-version-5, or 72-byte
// schema-version-4, or 64-byte schema-version-3, or 56-byte
// schema-version-2, or 32-byte schema-version-1) artifact, all rejected
// outright (no dual-version reader).

// Plan 0035 Milestone 4 (ADR-0081): schema bumped 5 -> 6, header size
// 88 -> 96 (a real, deliberate deviation from ADR-0081's own "one bump
// per BRDF slice" plan, same as Milestones 2/3's own bumps --
// anisotropyFactor/anisotropyRotation are two new plain-scalar fields, 8
// bytes total, appended at the existing tail, offset 88-95). Same
// rationale as every prior bump: no dual-version reader, every existing
// artifact at the old version/size is rejected outright, not silently
// accepted.
// Plan 0041 Milestone 1 (Spec 0041 R4, ADR-0089 Decision 5): schema
// bumped 6 -> 7, header 96 -> 108 -- emissive_factor, three floats (12
// bytes), appended at the existing tail, offset 96-107. Same rationale as
// every prior bump: no dual-version reader.
// Plan 0042 Milestone 1 (Spec 0042 R3, ADR-0090 Decision 4): schema bumped
// 7 -> 8, header 108 -> 116 -- alpha_mode (uint32) and alpha_cutoff
// (float) appended at the existing tail, offset 108-115. No dual-version
// reader.
// Plan 0046 Milestone 1 (ADR-0096): schema bumped 8 -> 9, header 116 ->
// 124 -- emissive_texture_asset_id (uint64, 0 = none) appended at the
// existing tail, offset 116-123, the normal_map_texture_asset_id
// precedent. No dual-version reader.
inline constexpr std::uint32_t kMaterialArtifactSchemaVersion = 9;
inline constexpr std::uint32_t kMappedMaterialArtifactSchemaVersion = 10;
inline constexpr std::uint32_t kOcclusionMaterialArtifactSchemaVersion = 11;
inline constexpr std::uint32_t kCombinedMaterialArtifactSchemaVersion = 12;
// ADR 0241: the v9 fields followed by the required little-endian uint32 value 1.
inline constexpr std::uint32_t kMirrorMaterialArtifactSchemaVersion = 13;
// Spec 0288 / ADR 0325: v9 header (124 B) + metallicRoughnessMap (8 B) + occlusionMap (8 B) + mirror flag 1 (4 B) = 144 B.
inline constexpr std::uint32_t kMappedMirrorMaterialArtifactSchemaVersion = 14;
// Spec 0313 / ADR 0347: v9 header (124 B) + 4 AssetIds (32 B) + layerTiling[4] (16 B) +
// heightContrast/macroStrength/normalStrength (12 B) + tilingSpace (4 B) = 188 B.
inline constexpr std::uint32_t kTerrainSplatMaterialArtifactSchemaVersion = 15;
// Spec 0336 / ADR 0370: v9 header (124 B) + 5 AssetIds (40 B) + 8 tilings (32 B) + 6 floats (24 B) + 3 u32s (12 B) = 232 B.
inline constexpr std::uint32_t kTerrainSplatArrayMaterialArtifactSchemaVersion = 16;
inline constexpr std::size_t kMaterialArtifactHeaderSizeBytes = 124;
inline constexpr std::size_t kTerrainSplatMaterialArtifactSizeBytes = 188;
inline constexpr std::size_t kTerrainSplatArrayMaterialArtifactSizeBytes = 232;
inline constexpr float kDefaultTerrainLayerTiling[4] = {0.2f, 0.2f, 0.2f, 0.2f};

// The value encodeMaterialArtifact()'s trailing emissive argument
// defaults to, so every pre-existing caller encodes "no emissive".
inline constexpr float kNoEmissiveFactor[3] = {0.0f, 0.0f, 0.0f};

// Every MaterialKind uses this identical 124-byte layout -- never a
// per-kind-length record (ADR-0066 item 3). baseColorFactor/
// metallicFactor/roughnessFactor/clearcoatFactor/clearcoatRoughness/
// sheenColor/sheenRoughness/anisotropyFactor/anisotropyRotation are
// present, but inert, for every kind that does not read them; only
// PbrDirectLit's own realization path reads the first three, only
// PbrClearcoat's reads clearcoatFactor/clearcoatRoughness, only
// PbrSheen's reads sheenColor/sheenRoughness, only PbrAnisotropic's
// reads anisotropyFactor/anisotropyRotation. normalMapTexture (`0` =
// none) is legal (non-zero) only for PbrDirectLit, PbrClearcoat,
// PbrSheen, or PbrAnisotropic -- enforced at parse time, not here.
struct DecodedMaterialArtifact {
  MaterialKind kind = MaterialKind::UnlitTextured;
  AssetId textureAsset = 0;
  MaterialSamplerFilter filter = MaterialSamplerFilter::Linear;
  MaterialSamplerAddressMode addressMode = MaterialSamplerAddressMode::Repeat;
  float baseColorFactor[4] = {1.0f, 1.0f, 1.0f, 1.0f};
  float metallicFactor = 1.0f;
  float roughnessFactor = 1.0f;
  AssetId normalMapTexture = 0;
  // Plan 0035 Milestone 2 (ADR-0081): offset 64(4)/68(4) -- see this
  // header's own top comment for the full byte table.
  float clearcoatFactor = 0.0f;
  float clearcoatRoughness = 0.0f;
  // Plan 0035 Milestone 3 (ADR-0081): offset 72(12)/84(4) -- see this
  // header's own top comment for the full byte table.
  float sheenColor[3] = {0.0f, 0.0f, 0.0f};
  float sheenRoughness = 0.0f;
  // Plan 0035 Milestone 4 (ADR-0081): offset 88(4)/92(4) -- see this
  // header's own top comment for the full byte table.
  float anisotropyFactor = 0.0f;
  float anisotropyRotation = 0.0f;
  // Plan 0041 Milestone 1 (ADR-0089): offset 96(12), range [0, 65504].
  float emissiveFactor[3] = {0.0f, 0.0f, 0.0f};
  // Plan 0042 Milestone 1 (ADR-0090): offset 108(4)/112(4); the cutoff's
  // range is [0, 1].
  MaterialAlphaMode alphaMode = MaterialAlphaMode::Opaque;
  float alphaCutoff = 0.5f;
  // Plan 0046 Milestone 1 (ADR-0096): offset 116(8), `0` = none. Legal
  // (non-zero) only for the PBR kinds -- enforced at parse time, not here.
  AssetId emissiveTexture = 0;
  AssetId metallicRoughnessMap = 0;
  AssetId occlusionMap = 0;
  std::uint32_t schemaVersion = kMaterialArtifactSchemaVersion;
  bool mirrorBackfaceNormal = false;
  // Spec 0313 / ADR 0347: PbrTerrainSplat artifact fields (schema 15, inert on v9..v14).
  AssetId macroTintMap = 0;
  AssetId layerAlbedoHeightAtlas = 0;
  AssetId layerNormalAtlas = 0;
  AssetId layerArmAtlas = 0;
  float layerTiling[4] = {0.2f, 0.2f, 0.2f, 0.2f};
  float heightContrast = 0.2f;
  float macroStrength = 1.0f;
  float normalStrength = 1.0f;
  MaterialTerrainTilingSpace tilingSpace = MaterialTerrainTilingSpace::WorldXz;
  // Spec 0336 / ADR 0370: PbrTerrainSplatArray artifact fields (schema 16, inert on v9..v15).
  AssetId splatWeightMap1 = 0;
  AssetId layerAlbedoHeightArray = 0;
  AssetId layerNormalArray = 0;
  AssetId layerArmArray = 0;
  float layerTilingHigh[4] = {0.2f, 0.2f, 0.2f, 0.2f};
  std::uint32_t layerCount = 4;
  float antiTileStrength = 0.0f;
  float slopeTriplanarStrength = 0.0f;
  float slopeTriplanarThreshold = 0.72f;
  std::uint32_t slopeLayerIndex = 0;
};

// kind/textureAsset/filter/addressMode/baseColorFactor/metallicFactor/
// roughnessFactor/normalMapTexture/clearcoatFactor/clearcoatRoughness/
// sheenColor/sheenRoughness/anisotropyFactor/anisotropyRotation are the
// caller's own already-validated values (checked by cookMaterial()
// before calling this) -- this function is a pure, always-succeeding
// byte serializer, matching encodeTextureArtifact()'s own "trusted
// input in, bytes out" shape.
[[nodiscard]] std::vector<std::byte> encodeMaterialArtifact(MaterialKind kind, AssetId textureAsset,
                                                             MaterialSamplerFilter filter,
                                                             MaterialSamplerAddressMode addressMode,
                                                             const float (&baseColorFactor)[4],
                                                             float metallicFactor, float roughnessFactor,
                                                             AssetId normalMapTexture, float clearcoatFactor,
                                                             float clearcoatRoughness,
                                                             const float (&sheenColor)[3], float sheenRoughness,
                                                             float anisotropyFactor, float anisotropyRotation,
                                                             const float (&emissiveFactor)[3] = kNoEmissiveFactor,
                                                             MaterialAlphaMode alphaMode = MaterialAlphaMode::Opaque,
                                                             float alphaCutoff = 0.5f,
                                                             AssetId emissiveTexture = 0,
                                                             AssetId metallicRoughnessMap = 0,
                                                             AssetId occlusionMap = 0,
                                                             bool mirrorBackfaceNormal = false,
                                                             AssetId macroTintMap = 0,
                                                             AssetId layerAlbedoHeightAtlas = 0,
                                                             AssetId layerNormalAtlas = 0,
                                                             AssetId layerArmAtlas = 0,
                                                             const float (&layerTiling)[4] = kDefaultTerrainLayerTiling,
                                                             float heightContrast = 0.2f, float macroStrength = 1.0f,
                                                             float normalStrength = 1.0f,
                                                             MaterialTerrainTilingSpace tilingSpace =
                                                                 MaterialTerrainTilingSpace::WorldXz);

// Spec 0336: encodes PbrTerrainSplatArray (schema 16, 232 B) or delegates other kinds cleanly.
[[nodiscard]] std::vector<std::byte> encodeMaterialArtifact(const MaterialAssetData& data);

[[nodiscard]] atlantis::Result<DecodedMaterialArtifact, MaterialArtifactDecodeError> decodeMaterialArtifact(
    const std::vector<std::byte>& bytes);

}  // namespace atlantis::asset_system
