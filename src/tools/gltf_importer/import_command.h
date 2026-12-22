#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/result.h>

#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::gltf_importer {

// Plan 0037 Milestone 3 (mesh slice). Four error categories per the
// Plan's own taxonomy; recoverable Result errors throughout, no
// exceptions. The importer is the sole producer of .amesh schema 5
// (uint32 indices) artifacts; each glTF primitive becomes exactly one output
// pair (<name>_mesh_<i>_<j>.amesh + .amesh.meta.txt) plus one import_report.txt.
enum class GltfImportError {
  // 1. Input/parse.
  InputUnreadable,
  MalformedGltf,  // cgltf parse or cgltf_validate failure not classified below
  BufferUnreadable,
  MissingTextureFile,  // a referenced texture's file is absent under the content root
  // 2. Unsupported content (Plan rulings: named, never silently skipped).
  NonTrianglesMode,
  NonIndexedPrimitive,
  MissingPosition,
  MissingRequiredAttribute,  // NORMAL or TEXCOORD_0 absent (Plan 0037 Ruling 9)
  UnsupportedIndexComponentType,
  UnsupportedMaterialExtension,  // a material extension outside Spec 0037's three
  UnsupportedTextureFeature,     // texCoord != 0, KHR_texture_transform, or one PNG/JPG as both colour and data
  UnsupportedSamplerWrap,        // MIRRORED_REPEAT, or wrapS != wrapT (v6 has one address mode)
  TextureWithoutSource,          // neither an MSFT_texture_dds nor a usable core image URI
  UnsupportedLightType,          // KHR_lights_punctual spot light (Plan 0037 Ruling 8)
  // 3. Value validation.
  OutOfRangeIndex,
  OutOfRangeAccessor,     // accessor reaches past its bufferView, or bufferView past its buffer
  AttributeCountMismatch,  // a primitive's attribute accessors disagree on vertex count
  NonFiniteVertex,
  NonUnitNormal,
  InvalidMaterialFactor,  // a used material factor is non-finite or outside [0, 1]
  InvalidNodeTransform,   // non-finite TRS value or a zero-length rotation quaternion
  NonDecomposableMatrix,  // node matrix non-finite, non-affine, zero-scale or sheared
  NegativeDeterminant,    // node transform mirrors (odd number of negative scale factors)
  InvalidLightValue,      // light colour outside [0, 1] or negative/non-finite intensity
  TooManyLights,          // more than 1 directional or 64 point lights, overlay included (Plan 0046 P7)
  TangentGenerationFailed,  // handedness conflict left after the split (a split defect, never expected)
  // 4. Output I/O.
  OutputDirectoryNotEmpty,
  OutputWriteFailed,
  // Plan 0046 Milestone 2 (ADR-0094 Decision 3, Plan 0046 P7): --overlay.
  OverlayUnreadable,            // the overlay file cannot be read
  OverlayMalformed,             // not a valid scene source, or the merged scene is not
  OverlayRenderableNode,        // an overlay node names a mesh
  OverlayParentOutsideOverlay,  // an overlay node parents to a node the overlay does not declare
  OverlaySecondCamera,          // the overlay declares more than one camera
  // Plan 0047 P7 / ruling I2: identity.
  CatalogSourceUnreadable,  // --catalog-source cannot be read
  CatalogSourceInvalid,     // the catalog source does not parse
  SourceNotInCatalog,       // no entry for content:<content-root name>/<glTF file name>
  CatalogTypeMismatch,      // that entry is not a gltf_import
  InvalidAssetSubKey,       // a derivation sub-key is empty or not ASCII after normalization
  InvalidNodeName,          // Spec 0069: invalid UTF-8/domain or over 255 encoded bytes
  LibraryManifestInvalid,   // Spec 0273 A1: --existing-library or --append-to-library unreadable/malformed
  IncompatibleSkeleton,     // Spec 0273 A1: animation-only glTF skeleton does not match target library
};

struct GltfImportSummary {
  std::uint32_t meshCount = 0;
  std::uint64_t totalVertices = 0;  // after the handedness split
  std::uint64_t totalIndices = 0;
  std::uint32_t meshesOverU16Range = 0;  // Spec 0036 workflow 1b's input census
  // Handedness split (human ruling 2026-09-19): vertices duplicated so no
  // vertex mixes tangent handedness across its faces (ADR-0073's generator
  // contract, unchanged).
  std::uint64_t splitVertices = 0;
  std::uint32_t meshesSplit = 0;
  double maxSplitGrowth = 0.0;  // largest splitVertices / source vertex count of one primitive
  std::string maxSplitGrowthMesh;
  // ADR-0073 Amendment 2026-09-19: vertices whose accumulated tangent was
  // degenerate (parallel to the normal or cancelled) and took the axis fallback.
  std::uint64_t degenerateFallbackVertices = 0;
  std::uint32_t meshesWithDegenerateFallback = 0;
  // Milestone 4 material slice (Plan 0037 Rulings 2/3/4/7).
  std::uint32_t materialCount = 0;
  std::uint32_t materialsSpecGlossFormula = 0;          // D3 Khronos conversion
  std::uint32_t materialsSpecGlossTextureFallback = 0;  // Ruling 2 dielectric fallback
  std::uint32_t materialsMetallicRoughness = 0;         // core glTF model, passed through
  std::uint32_t materialsTransmission = 0;              // subset of the above, reported only
  std::uint32_t materialsWhiteFallback = 0;             // Ruling 7
  std::uint32_t texturesReferenced = 0;
  std::uint32_t colorSpaceWarnings = 0;  // colour-used DDS tagged DXGI 99, cooked as sRGB (Spec 0046 Q8)
  // Milestone 5 scene slice (ADR-0083 D5/D6).
  std::uint32_t sceneNodeLines = 0;
  std::uint32_t sceneMeshLines = 0;
  std::uint32_t sceneLightLines = 0;
  std::uint32_t syntheticNodes = 0;  // extra primitives, or a light beside a mesh
  std::uint32_t sceneMaxDepth = 0;   // root = 1
  std::uint32_t meshesInstancedMoreThanOnce = 0;
  std::uint32_t nonUniformScaleNodes = 0;
  std::uint32_t primitivesWithoutMaterial = 0;
  std::uint32_t camerasDropped = 0;
  std::uint32_t overlayNodeLines = 0;  // Plan 0046 Milestone 2: appended by --overlay
  std::uint32_t skinnedMeshCount = 0;
  std::uint32_t animationClipCount = 0;
  std::string skeletonSignature;
  std::uint32_t paletteShareGroupCount = 0;
  std::vector<std::string> reportLines;  // import_report.txt body
};

// inputPath: the .gltf file. contentRoot: directory against which relative
// buffer URIs resolve (Plan's --content-root; Bistro's bistro.bin sits next
// to the .gltf; texture URIs resolve against it too). All output is written to a sibling staging directory and
// renamed to outputDir only after every file is written, so a failed import
// leaves no output behind. outputDir must be absent or empty.
//
// Output layout: <name>_mesh_<i>_<j>.amesh(.meta.txt) per primitive,
// <name>/materials/<i>.material.txt per material, the Ruling 7 white
// fallback texture when needed, <name>/<name>.scene.txt for the default
// scene, import_report.txt, and cook_manifest.txt -- the
// atlantis_asset_cooker invocations (textures, then materials, then the
// scene) that turn the generated sources into artifacts.
// Plan 0046 Milestone 2 (ADR-0094 Decision 3): overlayPath, when given,
// names a scene-v6 source of non-renderable nodes (camera, lights) merged
// into the imported scene -- appended after every imported id, its camera
// made active.
// Plan 0047 P5/P7 (ADR-0097 D4): importRoot is the glTF's own catalog-source
// GUID (resolveImportRoot()); every mesh, material, texture and the scene
// take GUIDs derived from it, and every imported scene node an EntityGuid
// derived from the scene's. The output carries them: mesh sidecars, scene
// v7 and material v10 text, and --guid= on each cook_manifest.txt line.
// Plan 0047 P12: each mesh also gets its catalog fragment,
// <name>_mesh_<i>_<j>.amesh.catalog.txt, located through {import_dir} so the
// output stays independent of where it is written; and each
// cook_manifest.txt line carries --catalog-id=content:<root path>#<sub-key>,
// the source its cooked record names.
[[nodiscard]] atlantis::Result<GltfImportSummary, GltfImportError> importGltf(
    const std::filesystem::path& inputPath, const std::filesystem::path& contentRoot,
    const std::filesystem::path& outputDir, const std::string& name,
    const atlantis::asset_system::AssetGuid& importRoot,
    const std::optional<std::filesystem::path>& overlayPath = std::nullopt,
    bool managedStaticMesh = false, bool stableKeys = false, bool textured = false,
    const std::optional<std::filesystem::path>& existingLibraryPath = std::nullopt);

// Spec 0273 A1: imports clips from a (possibly meshless) animation-only glTF onto an existing library's skeleton.
[[nodiscard]] atlantis::Result<GltfImportSummary, GltfImportError> importAnimationOnlyGltf(
    const std::filesystem::path& inputPath, const std::filesystem::path& contentRoot,
    const std::filesystem::path& targetLibraryPath, const std::filesystem::path& outputDir,
    const std::string& name, const atlantis::asset_system::AssetGuid& sourceGuid);

// Plan 0047 P7: the import root's GUID, looked up in the catalog source as
// content:<content-root name>/<glTF file name>, which must be a gltf_import
// entry.
[[nodiscard]] atlantis::Result<atlantis::asset_system::AssetGuid, GltfImportError> resolveImportRoot(
    const std::filesystem::path& catalogSourcePath, const std::filesystem::path& inputPath,
    const std::filesystem::path& contentRoot);

namespace detail {

struct ManagedImportKeys {
  std::vector<std::vector<std::string>> meshes;
  std::vector<std::string> materials;
  bool textured = false;
};

[[nodiscard]] inline std::string materialSubKey(std::size_t index, const ManagedImportKeys* keys) {
  return keys ? "material-key/" + keys->materials[index] : "material/" + std::to_string(index);
}

[[nodiscard]] inline std::string meshSubKey(std::size_t mesh, std::size_t primitive,
                                            const ManagedImportKeys* keys) {
  return keys ? keys->meshes[mesh][primitive] : "mesh/" + std::to_string(mesh) + "/" + std::to_string(primitive);
}

// Plan 0047 P5 / ruling I2: derivation for the importer's own sub-keys,
// which must be non-empty and ASCII -- otherwise InvalidAssetSubKey,
// never a silent hash.
[[nodiscard]] atlantis::Result<atlantis::asset_system::AssetGuid, GltfImportError> deriveImportAssetGuid(
    const atlantis::asset_system::AssetGuid& owner, std::string_view subKey);
[[nodiscard]] atlantis::Result<atlantis::asset_system::EntityGuid, GltfImportError> deriveImportEntityGuid(
    const atlantis::asset_system::AssetGuid& scene, std::string_view subKey);

// The tool string recorded in imported mesh sidecars (Plan 0047 P7: no
// spaces, so it fits the catalog's tool token).
inline constexpr std::string_view kImporterToolVersion = "atlantis-gltf-importer/1";

// Plan 0047 P7: the import root's catalog-source path,
// <content-root name>/<glTF file name>.
[[nodiscard]] std::string importRootPath(const std::filesystem::path& inputPath,
                                         const std::filesystem::path& contentRoot);

}  // namespace detail

// Derive the catalog identities without loading buffers or textures or writing an import unit.
[[nodiscard]] atlantis::Result<std::vector<atlantis::asset_system::AssetGuid>, GltfImportError> importAssetGuids(
    const std::filesystem::path& input, const atlantis::asset_system::AssetGuid& root, bool stableKeys = false, bool textured = false);

[[nodiscard]] const char* gltfImportErrorMessage(GltfImportError error) noexcept;

}  // namespace atlantis::gltf_importer
