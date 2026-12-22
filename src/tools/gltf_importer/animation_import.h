#pragma once

#include "import_command.h"

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/skeleton_library.h>
#include <atlantis/result.h>

#include <cstddef>
#include <string>
#include <string_view>
#include <vector>

struct cgltf_data;
struct cgltf_mesh;
struct cgltf_node;
struct cgltf_primitive;
struct cgltf_skin;

// glTF 2.0 skinning, skeleton normalization, and animation library extraction (Spec 0211 / Spec 0273).
namespace atlantis::gltf_importer::detail {

[[nodiscard]] const cgltf_skin* findSkinForMesh(
    const cgltf_data& data, std::size_t meshIndex,
    std::vector<atlantis::asset_system::AnimationImportDiagnostic>* outDiagnostics = nullptr);

[[nodiscard]] atlantis::Result<std::vector<atlantis::asset_system::SkinVertexInfluence>, GltfImportError>
readPrimitiveSkinInfluences(const cgltf_primitive& primitive, std::size_t jointCount);

[[nodiscard]] atlantis::Result<atlantis::asset_system::SkinAssetData, GltfImportError> buildSkinAssetData(
    const cgltf_data& data, const cgltf_skin& skin, atlantis::asset_system::AssetId meshAssetId,
    std::vector<atlantis::asset_system::SkinVertexInfluence> influences,
    std::vector<atlantis::asset_system::AnimationImportDiagnostic>* outDiagnostics = nullptr);

// Extracts glTF animations; filters to skin joints when skin != nullptr, or mesh nodes when filterMesh != nullptr.
[[nodiscard]] atlantis::Result<atlantis::asset_system::AnimationClipSet, GltfImportError> extractAnimationClipSet(
    const cgltf_data& data, const cgltf_skin* skin, const cgltf_mesh* filterMesh = nullptr);

// Builds a SkeletonDescriptor + ordered node list from skins[0] or (for meshless anim-only glTFs) animated node trees.
[[nodiscard]] atlantis::asset_system::SkeletonDescriptor extractSkeletonForAnimationOnly(
    const cgltf_data& data, std::string skeletonId, std::vector<const cgltf_node*>& outJointNodes,
    std::vector<atlantis::asset_system::AnimationImportDiagnostic>* outDiagnostics = nullptr);

// Extracts animation clips mapped against an explicit ordered joint-node array (used by --append-to-library).
[[nodiscard]] atlantis::Result<atlantis::asset_system::AnimationClipSet, GltfImportError>
extractAnimationClipSetForNodes(const cgltf_data& data, const std::vector<const cgltf_node*>& jointNodes);

// Builds persistent AnimationLibraryClip metadata entries with disambiguated sourceKeys and minted ClipIds.
[[nodiscard]] std::vector<atlantis::asset_system::AnimationLibraryClip> buildLibraryClipEntries(
    std::string_view sourceGuid, std::string_view skeletonSignature,
    const atlantis::asset_system::AnimationClipSet& clipSet, bool isSkinned);

}  // namespace atlantis::gltf_importer::detail
