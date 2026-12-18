#pragma once

#include "import_command.h"

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/result.h>

#include <cstddef>
#include <vector>

struct cgltf_data;
struct cgltf_mesh;
struct cgltf_primitive;
struct cgltf_skin;

// glTF 2.0 skinning & animation extraction (Spec 0211 R2; forward-declares cgltf types per ADR-0084).
namespace atlantis::gltf_importer::detail {

[[nodiscard]] const cgltf_skin* findSkinForMesh(const cgltf_data& data, std::size_t meshIndex) noexcept;

[[nodiscard]] atlantis::Result<std::vector<atlantis::asset_system::SkinVertexInfluence>, GltfImportError>
readPrimitiveSkinInfluences(const cgltf_primitive& primitive, std::size_t jointCount);

[[nodiscard]] atlantis::Result<atlantis::asset_system::SkinAssetData, GltfImportError> buildSkinAssetData(
    const cgltf_data& data, const cgltf_skin& skin, atlantis::asset_system::AssetId meshAssetId,
    std::vector<atlantis::asset_system::SkinVertexInfluence> influences);

// Extracts glTF animations; filters to skin joints when skin != nullptr, or mesh nodes when filterMesh != nullptr.
[[nodiscard]] atlantis::Result<atlantis::asset_system::AnimationClipSet, GltfImportError> extractAnimationClipSet(
    const cgltf_data& data, const cgltf_skin* skin, const cgltf_mesh* filterMesh = nullptr);

}  // namespace atlantis::gltf_importer::detail
