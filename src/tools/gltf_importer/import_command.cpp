#define CGLTF_IMPLEMENTATION
#include "import_command.h"

#include "animation_import.h"
#include "material_import.h"
#include "scene_import.h"

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/skeleton_library.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_catalog_source.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/asset_metadata.h>
#include <atlantis/asset_system/logical_path.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/mesh_source.h>
#include <atlantis/asset_system/mesh_tangent_generation.h>

#include <cgltf.h>

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <fstream>
#include <iterator>
#include <optional>
#include <set>
#include <system_error>
#include <variant>

// Plan 0037 Milestone 3: glTF mesh primitives -> .amesh schema 5. The one
// cgltf implementation translation unit in this target (the same
// single-TU discipline atlantis_asset_cooker applies to stb_image). D6: no
// coordinate conversion (identical conventions, ADR-0050). D7: COLOR_0
// absent -> white (Bistro has none); present -> RGB read, alpha dropped and
// reported. D8: upstream TANGENT read only for presence reporting, then
// discarded in favour of generateTangentsU32().

namespace atlantis::gltf_importer {

namespace {

namespace fs = std::filesystem;
using atlantis::asset_system::MeshSourceVertex;

struct CgltfDataGuard {
  cgltf_data* data = nullptr;
  ~CgltfDataGuard() {
    if (data != nullptr) cgltf_free(data);
  }
};

// Removes the staging directory on every exit path except a committed one.
struct StagingGuard {
  fs::path path;
  bool committed = false;
  ~StagingGuard() {
    if (!committed && !path.empty()) {
      std::error_code ec;
      fs::remove_all(path, ec);
    }
  }
};

// ADR-0063's own numeric-contract tolerance, reused verbatim via the
// canonical Asset System helpers (never a restated constant -- the
// artifact decoder enforces the same pair independently).
[[nodiscard]] bool isNormalInTolerance(float x, float y, float z) {
  return atlantis::asset_system::detail::isNormalLengthSquaredInTolerance(
      atlantis::asset_system::detail::computeNormalLengthSquared(x, y, z));
}

[[nodiscard]] bool writeBytes(const fs::path& path, const char* data, std::size_t size) {
  std::ofstream out(path, std::ios::binary | std::ios::trunc);
  if (!out.is_open()) return false;
  out.write(data, static_cast<std::streamsize>(size));
  out.flush();
  return out.good();
}

struct PrimitiveAccessors {
  const cgltf_accessor* position = nullptr;
  const cgltf_accessor* normal = nullptr;
  const cgltf_accessor* texcoord = nullptr;
  const cgltf_accessor* color = nullptr;
  const cgltf_accessor* tangent = nullptr;
};

[[nodiscard]] PrimitiveAccessors attributesOf(const cgltf_primitive& primitive) {
  PrimitiveAccessors result;
  for (cgltf_size i = 0; i < primitive.attributes_count; ++i) {
    const cgltf_attribute& attribute = primitive.attributes[i];
    switch (attribute.type) {
      case cgltf_attribute_type_position:
        result.position = attribute.data;
        break;
      case cgltf_attribute_type_normal:
        result.normal = attribute.data;
        break;
      case cgltf_attribute_type_texcoord:
        if (attribute.index == 0) result.texcoord = attribute.data;
        break;
      case cgltf_attribute_type_color:
        if (attribute.index == 0) result.color = attribute.data;
        break;
      case cgltf_attribute_type_tangent:
        result.tangent = attribute.data;
        break;
      default:
        break;
    }
  }
  return result;
}

// An accessor's bytes must lie inside its bufferView, and the bufferView
// inside its buffer. Checked by the importer itself (rather than left to
// cgltf_validate's coarse data_too_short) so the failure is a named error.
[[nodiscard]] bool isAccessorInRange(const cgltf_accessor& accessor) {
  if (accessor.is_sparse) return false;
  const cgltf_buffer_view* view = accessor.buffer_view;
  if (view == nullptr || view->buffer == nullptr) return false;
  if (view->offset > view->buffer->size || view->size > view->buffer->size - view->offset) return false;
  if (accessor.count == 0) return true;
  const cgltf_size elementSize = cgltf_calc_size(accessor.type, accessor.component_type);
  const cgltf_size stride = accessor.stride != 0 ? accessor.stride : elementSize;
  if (elementSize == 0 || accessor.offset > view->size) return false;
  const cgltf_size available = view->size - accessor.offset;
  if (elementSize > available) return false;
  return (accessor.count - 1) <= (available - elementSize) / stride;
}

// Every per-primitive structural check, run over the whole file before any
// output is produced and before cgltf_validate (whose failures would
// otherwise all collapse into MalformedGltf).
[[nodiscard]] atlantis::Result<std::monostate, GltfImportError> checkPrimitiveStructure(
    const cgltf_primitive& primitive) {
  using ResultT = atlantis::Result<std::monostate, GltfImportError>;
  if (primitive.type != cgltf_primitive_type_triangles) return ResultT::Err(GltfImportError::NonTrianglesMode);
  if (primitive.indices == nullptr) return ResultT::Err(GltfImportError::NonIndexedPrimitive);
  const PrimitiveAccessors accessors = attributesOf(primitive);
  if (accessors.position == nullptr) return ResultT::Err(GltfImportError::MissingPosition);
  if (accessors.normal == nullptr || accessors.texcoord == nullptr) {
    return ResultT::Err(GltfImportError::MissingRequiredAttribute);
  }
  const cgltf_component_type indexType = primitive.indices->component_type;
  if (primitive.indices->type != cgltf_type_scalar ||
      (indexType != cgltf_component_type_r_8u && indexType != cgltf_component_type_r_16u &&
       indexType != cgltf_component_type_r_32u)) {
    return ResultT::Err(GltfImportError::UnsupportedIndexComponentType);
  }
  for (cgltf_size i = 0; i < primitive.attributes_count; ++i) {
    if (!isAccessorInRange(*primitive.attributes[i].data)) return ResultT::Err(GltfImportError::OutOfRangeAccessor);
  }
  if (!isAccessorInRange(*primitive.indices)) return ResultT::Err(GltfImportError::OutOfRangeAccessor);
  const cgltf_size vertexCount = accessors.position->count;
  for (cgltf_size i = 0; i < primitive.attributes_count; ++i) {
    if (primitive.attributes[i].data->count != vertexCount) {
      return ResultT::Err(GltfImportError::AttributeCountMismatch);
    }
  }
  for (cgltf_size i = 0; i < primitive.indices->count; ++i) {
    if (cgltf_accessor_read_index(primitive.indices, i) >= vertexCount) {
      return ResultT::Err(GltfImportError::OutOfRangeIndex);
    }
  }
  return ResultT::Ok(std::monostate{});
}

// ---- Handedness split (human ruling 2026-09-19) ----------------------------
//
// ADR-0073's generator rejects a whole mesh when any vertex receives face
// tangent frames of both handedness signs -- standard in production assets
// that mirror or reuse UVs. The generator and its contract stay unchanged;
// instead, before calling it, the importer duplicates each conflicting
// vertex so every vertex sees one sign only: the first sign the generator
// would record keeps the original index, the other sign's faces are
// rewritten to a new, identical copy appended after all source vertices.
//
// The per-face sign below MUST be computed exactly as generateTangentsU32()'s
// accumulation stage computes it (src/asset_system/src/mesh_tangent_
// generation.cpp, ADR-0073 Decision item 3 and its 2026-09-06 Accepted
// Correction): same double-precision operations, same order, same epsilons.
// Any divergence surfaces as a TangentHandednessConflict from the generator
// call that follows, never as a silently wrong tangent.

struct Vec3d {
  double x = 0.0;
  double y = 0.0;
  double z = 0.0;
};

[[nodiscard]] Vec3d sub(const Vec3d& a, const Vec3d& b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
[[nodiscard]] Vec3d scale(const Vec3d& a, double s) { return {a.x * s, a.y * s, a.z * s}; }
[[nodiscard]] double dot(const Vec3d& a, const Vec3d& b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
[[nodiscard]] Vec3d cross(const Vec3d& a, const Vec3d& b) {
  return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x};
}
[[nodiscard]] double length(const Vec3d& a) { return std::sqrt(dot(a, a)); }
[[nodiscard]] Vec3d positionOf(const MeshSourceVertex& v) {
  return {static_cast<double>(v.positionX), static_cast<double>(v.positionY), static_cast<double>(v.positionZ)};
}
[[nodiscard]] Vec3d normalOf(const MeshSourceVertex& v) {
  return {static_cast<double>(v.normalX), static_cast<double>(v.normalY), static_cast<double>(v.normalZ)};
}

constexpr double kUvDegeneracyEpsilon = 1e-12;
constexpr double kHandednessZeroTiebreakEpsilon = 1e-9;
constexpr double kGeometricDegeneracyRatioEpsilon = 1e-12;

[[nodiscard]] double signWithTiebreak(double value) {
  if (std::abs(value) < kHandednessZeroTiebreakEpsilon) return 1.0;
  return value > 0.0 ? 1.0 : -1.0;
}

// Returns the number of vertices appended. Deterministic: corners are
// visited in index-buffer order, duplicates appended in ascending source
// vertex order.
[[nodiscard]] std::size_t splitHandednessConflicts(
    std::vector<MeshSourceVertex>& vertices,
    std::vector<std::uint32_t>& indices,
    std::vector<atlantis::asset_system::SkinVertexInfluence>* influences = nullptr) {
  // Per corner: 0 = contributes nothing (degenerate face), otherwise +-1.
  std::vector<std::int8_t> cornerSign(indices.size(), 0);
  for (std::size_t i = 0; i + 2 < indices.size(); i += 3) {
    const std::uint32_t v0 = indices[i];
    const std::uint32_t v1 = indices[i + 1];
    const std::uint32_t v2 = indices[i + 2];

    const Vec3d p0 = positionOf(vertices[v0]);
    const Vec3d p1 = positionOf(vertices[v1]);
    const Vec3d p2 = positionOf(vertices[v2]);
    const Vec3d e1 = sub(p1, p0);
    const Vec3d e2 = sub(p2, p0);
    const Vec3d e3 = sub(p2, p1);

    const double edgeScale = std::max({length(e1), length(e2), length(e3)});
    if (edgeScale == 0.0) continue;
    const double area2 = length(cross(e1, e2));
    if (area2 / (edgeScale * edgeScale) < kGeometricDegeneracyRatioEpsilon) continue;

    const double d1u = static_cast<double>(vertices[v1].uvU) - static_cast<double>(vertices[v0].uvU);
    const double d1v = static_cast<double>(vertices[v1].uvV) - static_cast<double>(vertices[v0].uvV);
    const double d2u = static_cast<double>(vertices[v2].uvU) - static_cast<double>(vertices[v0].uvU);
    const double d2v = static_cast<double>(vertices[v2].uvV) - static_cast<double>(vertices[v0].uvV);
    const double det = d1u * d2v - d2u * d1v;
    if (std::abs(det) < kUvDegeneracyEpsilon) continue;

    const Vec3d tFace = scale(sub(scale(e1, d2v), scale(e2, d1v)), 1.0 / det);
    const Vec3d bFace = scale(sub(scale(e2, d1u), scale(e1, d2u)), 1.0 / det);
    for (std::size_t corner = 0; corner < 3; ++corner) {
      const Vec3d normal = normalOf(vertices[indices[i + corner]]);
      cornerSign[i + corner] = signWithTiebreak(dot(cross(normal, tFace), bFace)) > 0.0 ? 1 : -1;
    }
  }

  const std::size_t sourceCount = vertices.size();
  std::vector<std::int8_t> firstSign(sourceCount, 0);
  std::vector<bool> conflicted(sourceCount, false);
  for (std::size_t c = 0; c < indices.size(); ++c) {
    if (cornerSign[c] == 0) continue;
    const std::uint32_t v = indices[c];
    if (firstSign[v] == 0) {
      firstSign[v] = cornerSign[c];
    } else if (firstSign[v] != cornerSign[c]) {
      conflicted[v] = true;
    }
  }

  std::vector<std::uint32_t> duplicateOf(sourceCount, 0);
  for (std::size_t v = 0; v < sourceCount; ++v) {
    if (!conflicted[v]) continue;
    duplicateOf[v] = static_cast<std::uint32_t>(vertices.size());
    vertices.push_back(vertices[v]);
    if (influences != nullptr && v < influences->size()) influences->push_back((*influences)[v]);
  }
  for (std::size_t c = 0; c < indices.size(); ++c) {
    const std::uint32_t v = indices[c];
    if (v < sourceCount && conflicted[v] && cornerSign[c] != 0 && cornerSign[c] != firstSign[v]) {
      indices[c] = duplicateOf[v];
    }
  }
  return vertices.size() - sourceCount;
}

[[nodiscard]] std::string formatPercent(double ratio) {
  char buffer[32];
  std::snprintf(buffer, sizeof buffer, "%.2f%%", ratio * 100.0);
  return buffer;
}

}  // namespace

const char* gltfImportErrorMessage(GltfImportError error) noexcept {
  switch (error) {
    case GltfImportError::InputUnreadable:
      return "input .gltf unreadable";
    case GltfImportError::MalformedGltf:
      return "malformed or invalid glTF (cgltf parse/validate failed)";
    case GltfImportError::BufferUnreadable:
      return "buffer URI unreadable";
    case GltfImportError::MissingTextureFile:
      return "a referenced texture file is missing under the content root";
    case GltfImportError::NonTrianglesMode:
      return "primitive mode is not TRIANGLES";
    case GltfImportError::NonIndexedPrimitive:
      return "primitive is not indexed";
    case GltfImportError::MissingPosition:
      return "primitive has no POSITION attribute";
    case GltfImportError::MissingRequiredAttribute:
      return "primitive has no NORMAL or no TEXCOORD_0 attribute";
    case GltfImportError::UnsupportedIndexComponentType:
      return "index accessor is not scalar u8/u16/u32";
    case GltfImportError::UnsupportedMaterialExtension:
      return "material uses an extension outside the supported set";
    case GltfImportError::UnsupportedTextureFeature:
      return "texture uses texCoord != 0, KHR_texture_transform, or one image as both colour and data";
    case GltfImportError::UnsupportedSamplerWrap:
      return "sampler uses MIRRORED_REPEAT or different wrapS/wrapT";
    case GltfImportError::TextureWithoutSource:
      return "texture has no usable MSFT_texture_dds or image source";
    case GltfImportError::UnsupportedLightType:
      return "KHR_lights_punctual spot lights are not supported";
    case GltfImportError::OutOfRangeIndex:
      return "index value >= vertex count";
    case GltfImportError::OutOfRangeAccessor:
      return "accessor extends past its bufferView or buffer (or is sparse)";
    case GltfImportError::AttributeCountMismatch:
      return "primitive attribute accessors differ in vertex count";
    case GltfImportError::NonFiniteVertex:
      return "non-finite vertex float";
    case GltfImportError::NonUnitNormal:
      return "normal outside unit-length tolerance";
    case GltfImportError::InvalidMaterialFactor:
      return "material factor non-finite or outside [0, 1]";
    case GltfImportError::InvalidNodeTransform:
      return "node transform non-finite or rotation quaternion zero";
    case GltfImportError::InvalidNodeName:
      return "node name is invalid UTF-8, contains a control/line separator, or exceeds 255 bytes";
    case GltfImportError::NonDecomposableMatrix:
      return "node matrix is non-finite, non-affine, zero-scale or sheared";
    case GltfImportError::NegativeDeterminant:
      return "node transform mirrors (negative determinant)";
    case GltfImportError::InvalidLightValue:
      return "light colour outside [0, 1] or intensity negative/non-finite";
    case GltfImportError::TooManyLights:
      return "more than 1 directional or 64 point lights (overlay included)";
    case GltfImportError::TangentGenerationFailed:
      return "tangent generation failed (handedness conflict left after the vertex split)";
    case GltfImportError::OutputDirectoryNotEmpty:
      return "output directory exists and is not empty";
    case GltfImportError::OutputWriteFailed:
      return "output write failed";
    case GltfImportError::OverlayUnreadable:
      return "overlay file unreadable";
    case GltfImportError::OverlayMalformed:
      return "overlay is not a valid scene source, or the merged scene is not";
    case GltfImportError::OverlayRenderableNode:
      return "overlay node names a mesh (an overlay holds only cameras and lights)";
    case GltfImportError::OverlayParentOutsideOverlay:
      return "overlay node parents to a node outside the overlay";
    case GltfImportError::OverlaySecondCamera:
      return "overlay declares more than one camera";
    case GltfImportError::CatalogSourceUnreadable:
      return "catalog source unreadable";
    case GltfImportError::CatalogSourceInvalid:
      return "catalog source invalid";
    case GltfImportError::SourceNotInCatalog:
      return "SourceNotInCatalog: the glTF has no catalog-source entry (content:<content-root name>/<glTF name>)";
    case GltfImportError::CatalogTypeMismatch:
      return "CatalogTypeMismatch: the glTF's catalog-source entry is not a gltf_import";
    case GltfImportError::InvalidAssetSubKey:
      return "a derivation sub-key is empty or not ASCII (Plan 0047 ruling I2)";
    case GltfImportError::LibraryManifestInvalid:
      return "existing or target animation library manifest is unreadable or invalid (Spec 0273)";
    case GltfImportError::IncompatibleSkeleton:
      return "incoming animation-only skeleton is incompatible with target library skeleton (Spec 0273)";
  }
  return "unknown gltf import error";
}

namespace detail {

atlantis::Result<atlantis::asset_system::AssetGuid, GltfImportError> deriveImportAssetGuid(
    const atlantis::asset_system::AssetGuid& owner, std::string_view subKey) {
  using ResultT = atlantis::Result<atlantis::asset_system::AssetGuid, GltfImportError>;
  const bool ascii = std::all_of(subKey.begin(), subKey.end(), [](char c) { return static_cast<unsigned char>(c) < 0x80; });
  if (subKey.empty() || !ascii) return ResultT::Err(GltfImportError::InvalidAssetSubKey);
  return ResultT::Ok(atlantis::asset_system::deriveAssetGuid(owner, subKey));
}

atlantis::Result<atlantis::asset_system::EntityGuid, GltfImportError> deriveImportEntityGuid(
    const atlantis::asset_system::AssetGuid& scene, std::string_view subKey) {
  using ResultT = atlantis::Result<atlantis::asset_system::EntityGuid, GltfImportError>;
  const auto checked = deriveImportAssetGuid(scene, subKey);
  if (checked.isErr()) return ResultT::Err(checked.error());
  return ResultT::Ok(atlantis::asset_system::deriveEntityGuid(scene, subKey));
}

std::string importRootPath(const fs::path& inputPath, const fs::path& contentRoot) {
  fs::path root = contentRoot.lexically_normal();
  if (root.filename().empty()) root = root.parent_path();
  return root.filename().string() + "/" + inputPath.filename().string();
}

}  // namespace detail

atlantis::Result<atlantis::asset_system::AssetGuid, GltfImportError> resolveImportRoot(
    const fs::path& catalogSourcePath, const fs::path& inputPath, const fs::path& contentRoot) {
  using ResultT = atlantis::Result<atlantis::asset_system::AssetGuid, GltfImportError>;
  std::ifstream in(catalogSourcePath, std::ios::binary);
  if (!in.is_open()) return ResultT::Err(GltfImportError::CatalogSourceUnreadable);
  const std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  const auto catalog = atlantis::asset_system::parseAssetCatalogSource(text);
  if (catalog.isErr()) return ResultT::Err(GltfImportError::CatalogSourceInvalid);

  const atlantis::asset_system::CatalogSourceEntry* entry =
      catalog.value().find(atlantis::asset_system::CatalogRoot::Content, detail::importRootPath(inputPath, contentRoot));
  if (entry == nullptr) return ResultT::Err(GltfImportError::SourceNotInCatalog);
  if (entry->type != atlantis::asset_system::CatalogAssetType::GltfImport) {
    return ResultT::Err(GltfImportError::CatalogTypeMismatch);
  }
  return ResultT::Ok(entry->guid);
}

namespace {

bool validManagedResources(const cgltf_data& data, const fs::path* texturedRoot = nullptr) {
  const auto& buffer = data.buffers[0];
  if (buffer.extensions_count || !buffer.uri) return false;
  namespace textured = atlantis::asset_system::textured_gltf;
  if (texturedRoot && textured::bufferPath(buffer.uri)) {
    const auto path = *texturedRoot / buffer.uri;
    std::error_code ec;
    if (buffer.size == 0 || buffer.size > textured::kBufferBytes ||
        !fs::is_regular_file(fs::symlink_status(path, ec)) || ec || fs::file_size(path, ec) != buffer.size || ec)
      return false;
  } else {
    std::string_view encoded(buffer.uri);
    constexpr std::string_view octets = "data:application/octet-stream;base64,";
    constexpr std::string_view gltfBuffer = "data:application/gltf-buffer;base64,";
    if (encoded.starts_with(octets)) encoded.remove_prefix(octets.size());
    else if (encoded.starts_with(gltfBuffer)) encoded.remove_prefix(gltfBuffer.size());
    else return false;
    if (encoded.empty() || encoded.size() % 4 != 0) return false;
    const std::size_t padding = encoded.ends_with("==") ? 2 : encoded.ends_with('=') ? 1 : 0;
    if (buffer.size != encoded.size() / 4 * 3 - padding) return false;
    for (const char c : encoded.substr(0, encoded.size() - padding)) {
      if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
            (c >= '0' && c <= '9') || c == '+' || c == '/')) return false;
    }
  }
  for (cgltf_size i = 0; i < data.buffer_views_count; ++i) {
    const auto& view = data.buffer_views[i];
    if (view.extensions_count || view.has_meshopt_compression ||
        view.buffer != &buffer || view.offset > buffer.size || view.size > buffer.size - view.offset) return false;
  }
  for (cgltf_size i = 0; i < data.accessors_count; ++i) {
    const auto& accessor = data.accessors[i];
    if (accessor.extensions_count || !accessor.buffer_view || accessor.is_sparse || !accessor.count ||
        accessor.count > buffer.size || accessor.stride > buffer.size || accessor.offset > accessor.buffer_view->size)
      return false;
  }
  return true;
}

bool validManagedStaticMesh(const cgltf_data& data) {
  if (data.file_type != cgltf_file_type_gltf || !data.asset.version ||
      std::string_view(data.asset.version) != "2.0" ||
      data.scenes_count != 1 || data.scenes[0].nodes_count != 1 ||
      data.nodes_count != 1 || !data.nodes[0].mesh || data.meshes_count != 1 ||
      data.meshes[0].primitives_count != 1 || data.meshes[0].primitives[0].targets_count ||
      data.materials_count > 1 || data.buffers_count != 1 || data.images_count ||
      data.textures_count || data.extensions_used_count || data.extensions_required_count ||
      data.data_extensions_count || data.skins_count || data.animations_count || data.cameras_count)
    return false;
  const auto& primitive = data.meshes[0].primitives[0];
  return !data.asset.extensions_count && !data.nodes[0].extensions_count && !data.scenes[0].extensions_count &&
         !data.meshes[0].extensions_count && !primitive.extensions_count && !primitive.has_draco_mesh_compression &&
         (!data.materials_count || !data.materials[0].extensions_count) && validManagedResources(data);
}

bool validManagedStaticGroup(const cgltf_data& data, const fs::path* texturedRoot = nullptr) {
  if (data.file_type != cgltf_file_type_gltf || !data.asset.version ||
      std::string_view(data.asset.version) != "2.0" || data.scenes_count != 1 ||
      !data.scenes[0].nodes_count || !data.nodes_count || data.nodes_count > 63 ||
      data.meshes_count > 63 || data.materials_count > 63 || data.buffers_count != 1 ||
      (!texturedRoot && (data.images_count || data.textures_count || data.samplers_count)) || data.skins_count ||
      data.animations_count || data.cameras_count || data.lights_count || data.variants_count ||
      data.extensions_used_count || data.extensions_required_count || data.data_extensions_count ||
      data.asset.extensions_count || data.scenes[0].extensions_count) return false;

  if (!validManagedResources(data, texturedRoot)) return false;

  const auto& source = data.scenes[0];
  std::vector<const cgltf_node*> stack(source.nodes, source.nodes + source.nodes_count);
  std::set<const cgltf_node*> nodes;
  std::set<const cgltf_mesh*> meshes;
  std::set<const cgltf_material*> materials;
  std::size_t emitted = data.nodes_count;
  std::size_t renderables = 0;
  std::size_t vertices = 0;
  std::size_t indices = 0;
  while (!stack.empty()) {
    const auto* current = stack.back();
    stack.pop_back();
    if (!nodes.insert(current).second || current->camera || current->light || current->skin ||
        current->extensions_count || current->has_mesh_gpu_instancing || current->weights_count ||
        (current->has_matrix && (current->has_translation || current->has_rotation || current->has_scale)) ||
        (current->has_scale && std::ranges::any_of(current->scale, [](float axis) { return axis == 0; })))
      return false;
    for (std::size_t i = 0; i < current->children_count; ++i) stack.push_back(current->children[i]);
    const auto* sourceMesh = current->mesh;
    if (!sourceMesh) continue;
    const auto count = sourceMesh->primitives_count;
    if (!count || (count > 1 && count > 63 - emitted)) return false;
    if (count > 1) emitted += count;
    renderables += count;
    if (!meshes.insert(sourceMesh).second) continue;
    if (sourceMesh->extensions_count || sourceMesh->weights_count || sourceMesh->target_names_count) return false;
    for (std::size_t i = 0; i < count; ++i) {
      const auto& p = sourceMesh->primitives[i];
      const auto positions = attributesOf(p).position;
      if (p.targets_count || p.extensions_count || p.has_draco_mesh_compression || p.mappings_count ||
          !positions || !p.indices || positions->count > 262144 - vertices ||
          p.indices->count > 786432 - indices) return false;
      vertices += positions->count;
      indices += p.indices->count;
      if (p.material) materials.insert(p.material);
    }
  }
  if (nodes.size() != data.nodes_count || meshes.size() != data.meshes_count ||
      materials.size() != data.materials_count || renderables < 2) return false;
  for (const auto* mat : materials) {
    // cgltf stores recognized extensions separately from extensions_count.
    // Reject them even when the source omitted the top-level declaration.
    if (mat->extensions_count || mat->unlit || mat->has_pbr_specular_glossiness || mat->has_clearcoat ||
        mat->has_transmission || mat->has_volume || mat->has_ior || mat->has_specular || mat->has_sheen ||
        mat->has_emissive_strength || mat->has_iridescence || mat->has_diffuse_transmission ||
        mat->has_anisotropy || mat->has_dispersion || mat->double_sided ||
        mat->alpha_mode != cgltf_alpha_mode_opaque || mat->pbr_metallic_roughness.base_color_factor[3] != 1 ||
        std::ranges::any_of(mat->emissive_factor, [](float channel) { return channel != 0; })) return false;
  }
  return true;
}

// Read only an exact reserved member from cgltf's retained extras object.
// A repeated member, escaped spelling or wrong JSON type cannot supply a key.
std::optional<std::string_view> extraMember(const cgltf_data& source, const cgltf_extras& extras,
                                            std::string_view name, jsmntype_t type) {
  if (!source.json || extras.end_offset <= extras.start_offset || extras.end_offset > source.json_size)
    return std::nullopt;
  const std::string_view data{source.json + extras.start_offset, extras.end_offset - extras.start_offset};
  jsmn_parser parser;
  jsmn_init(&parser);
  const int count = jsmn_parse(&parser, data.data(), data.size(), nullptr, 0);
  if (count < 3) return std::nullopt;
  std::vector<jsmntok_t> tokens(static_cast<std::size_t>(count));
  jsmn_init(&parser);
  if (jsmn_parse(&parser, data.data(), data.size(), tokens.data(), tokens.size()) != count ||
      tokens.front().type != JSMN_OBJECT) return std::nullopt;
  const auto spelling = [&](int i) {
    const auto& token = tokens[static_cast<std::size_t>(i)];
    return data.substr(static_cast<std::size_t>(token.start), static_cast<std::size_t>(token.end - token.start));
  };
  std::optional<std::string_view> value;
  for (int i = 1; i + 1 < count;) {
    if (spelling(i) == name) {
      if (value || tokens[static_cast<std::size_t>(i + 1)].type != type) return std::nullopt;
      value = spelling(i + 1);
    }
    i = cgltf_skip_json(tokens.data(), i + 1);
    if (i < 0) return std::nullopt;
  }
  return value;
}

std::optional<detail::ManagedImportKeys> managedImportKeys(const cgltf_data& data, const fs::path* texturedRoot) {
  if (extraMember(data, data.asset.extras, "atlantisReimportIdentity", JSMN_PRIMITIVE) != "1" ||
      !validManagedStaticGroup(data, texturedRoot)) return std::nullopt;
  const auto id = [&data](const cgltf_extras& extras) -> std::optional<std::string> {
    const auto value = extraMember(data, extras, "atlantisId", JSMN_STRING);
    if (!value || value->empty() || value->size() > 32 || value->front() < 'a' || value->front() > 'z' ||
        !std::ranges::all_of(*value, [](char c) {
          return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
        })) return std::nullopt;
    return std::string(*value);
  };
  detail::ManagedImportKeys keys;
  keys.textured = texturedRoot != nullptr;
  std::set<std::string> meshes, materials;
  for (std::size_t i = 0; i < data.meshes_count; ++i) {
    const auto& mesh = data.meshes[i];
    const auto meshId = id(mesh.extras);
    if (!meshId || !meshes.insert(*meshId).second) return std::nullopt;
    std::set<std::string> slots;
    auto& parts = keys.meshes.emplace_back();
    for (std::size_t p = 0; p < mesh.primitives_count; ++p) {
      const auto slot = id(mesh.primitives[p].extras);
      if (!slot || !slots.insert(*slot).second) return std::nullopt;
      parts.push_back("mesh-key/" + *meshId + "/" + *slot);
    }
  }
  for (std::size_t i = 0; i < data.materials_count; ++i) {
    auto material = id(data.materials[i].extras);
    if (!material || !materials.insert(*material).second) return std::nullopt;
    keys.materials.push_back(std::move(*material));
  }
  return keys;
}

}  // namespace

atlantis::Result<std::vector<atlantis::asset_system::AssetGuid>, GltfImportError> importAssetGuids(
    const fs::path& input, const atlantis::asset_system::AssetGuid& root, bool stableKeys, bool textured) {
  namespace as = atlantis::asset_system;
  using ResultT = atlantis::Result<std::vector<as::AssetGuid>, GltfImportError>;
  const auto contentRoot = input.parent_path();
  if (textured) {
    std::error_code ec;
    if (!stableKeys || input.filename() != "source.gltf" ||
        fs::file_size(input, ec) > as::textured_gltf::kJsonBytes || ec)
      return ResultT::Err(GltfImportError::MalformedGltf);
  }
  std::ifstream stream(input, std::ios::binary);
  if (!stream) return ResultT::Err(GltfImportError::InputUnreadable);
  const std::string text((std::istreambuf_iterator<char>(stream)), {});
  if (stream.bad()) return ResultT::Err(GltfImportError::InputUnreadable);
  CgltfDataGuard guard;
  cgltf_options options{};
  if (cgltf_parse(&options, text.data(), text.size(), &guard.data) != cgltf_result_success || !guard.data)
    return ResultT::Err(GltfImportError::MalformedGltf);

  const auto keys = stableKeys ? managedImportKeys(*guard.data, textured ? &contentRoot : nullptr) : std::nullopt;
  if (textured && keys) {
    const auto materials = detail::checkMaterials(*guard.data, contentRoot, true);
    if (materials.isErr()) return ResultT::Err(materials.error());
  }
  if (stableKeys && !keys) return ResultT::Err(GltfImportError::InvalidAssetSubKey);
  const auto* keyed = keys ? &*keys : nullptr;

  std::vector<as::AssetGuid> guids{as::deriveAssetGuid(root, "scene")};
  for (cgltf_size mesh = 0; mesh < guard.data->meshes_count; ++mesh) {
    for (cgltf_size primitive = 0; primitive < guard.data->meshes[mesh].primitives_count; ++primitive) {
      guids.push_back(as::deriveAssetGuid(root, detail::meshSubKey(mesh, primitive, keyed)));
    }
  }
  const auto materials = detail::collectMaterialAssetGuids(*guard.data, input.parent_path(), root, guids, keyed);
  if (materials.isErr()) return ResultT::Err(materials.error());
  return ResultT::Ok(std::move(guids));
}

atlantis::Result<GltfImportSummary, GltfImportError> importGltf(
    const fs::path& inputPath, const fs::path& contentRoot, const fs::path& outputDir, const std::string& name,
    const atlantis::asset_system::AssetGuid& importRoot, const std::optional<fs::path>& overlayPath,
    bool managedStaticMesh, bool stableKeys, bool textured, const std::optional<fs::path>& existingLibraryPath) {
  using ResultT = atlantis::Result<GltfImportSummary, GltfImportError>;
  if ((stableKeys && !managedStaticMesh) || (textured && !stableKeys)) return ResultT::Err(GltfImportError::InvalidAssetSubKey);
  if (managedStaticMesh) {
    std::error_code ec;
    const auto size = fs::file_size(inputPath, ec);
    if (ec || size > 16 * 1024 * 1024 || overlayPath || inputPath.extension() != ".gltf" ||
        (textured && inputPath.filename() != "source.gltf"))
      return ResultT::Err(GltfImportError::MalformedGltf);
  }

  // Plan 0046 Milestone 2 (ADR-0094 Decision 3): the overlay is read and
  // parsed first, so every overlay rule fails before any output exists.
  std::optional<atlantis::asset_system::ParsedSceneSource> overlay;
  if (overlayPath) {
    std::ifstream in(*overlayPath, std::ios::binary);
    if (!in.is_open()) return ResultT::Err(GltfImportError::OverlayUnreadable);
    const std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    auto parsed = atlantis::asset_system::parseSceneSource(text);
    if (parsed.isErr()) {
      return ResultT::Err(parsed.error() == atlantis::asset_system::SceneSourceParseError::TooManyLights
                              ? GltfImportError::TooManyLights
                              : GltfImportError::OverlayMalformed);
    }
    overlay = std::move(parsed.value());
  }
  const atlantis::asset_system::ParsedSceneSource* overlayPtr = overlay ? &*overlay : nullptr;

  CgltfDataGuard guard;
  cgltf_options options{};
  const cgltf_result parseResult = cgltf_parse_file(&options, inputPath.string().c_str(), &guard.data);
  if (parseResult == cgltf_result_file_not_found || parseResult == cgltf_result_io_error) {
    return ResultT::Err(GltfImportError::InputUnreadable);
  }
  if (parseResult != cgltf_result_success || guard.data == nullptr) {
    return ResultT::Err(GltfImportError::MalformedGltf);
  }
  if (managedStaticMesh && !textured && !validManagedStaticMesh(*guard.data) && !validManagedStaticGroup(*guard.data))
    return ResultT::Err(GltfImportError::MalformedGltf);
  const auto keys = stableKeys ? managedImportKeys(*guard.data, textured ? &contentRoot : nullptr) : std::nullopt;
  if (stableKeys && !keys) return ResultT::Err(GltfImportError::InvalidAssetSubKey);
  const auto* keyed = keys ? &*keys : nullptr;
  // cgltf concatenates relative buffer URIs onto this path verbatim --
  // it must end with a directory separator or the first path segment
  // merges ("content/bistro" + "bistro.bin").
  std::string contentDir = contentRoot.string();
  if (!contentDir.empty() && contentDir.back() != '/' && contentDir.back() != '\\') contentDir += '/';
  const cgltf_result bufferResult = cgltf_load_buffers(&options, guard.data, contentDir.c_str());
  if (bufferResult != cgltf_result_success) return ResultT::Err(GltfImportError::BufferUnreadable);

  for (cgltf_size m = 0; m < guard.data->meshes_count; ++m) {
    const cgltf_mesh& mesh = guard.data->meshes[m];
    for (cgltf_size p = 0; p < mesh.primitives_count; ++p) {
      const auto structure = checkPrimitiveStructure(mesh.primitives[p]);
      if (structure.isErr()) return ResultT::Err(structure.error());
    }
  }
  if (cgltf_validate(guard.data) != cgltf_result_success) return ResultT::Err(GltfImportError::MalformedGltf);
  const auto materialCheck = detail::checkMaterials(*guard.data, contentRoot, textured);
  if (materialCheck.isErr()) return ResultT::Err(materialCheck.error());
  const auto sceneCheck = detail::checkScene(*guard.data, overlayPtr);
  if (sceneCheck.isErr()) return ResultT::Err(sceneCheck.error());

  std::error_code ec;
  if (fs::exists(outputDir, ec) && !fs::is_empty(outputDir, ec)) {
    return ResultT::Err(GltfImportError::OutputDirectoryNotEmpty);
  }
  StagingGuard staging;
  staging.path = outputDir.parent_path() / (outputDir.filename().string() + ".importing");
  fs::remove_all(staging.path, ec);
  if (!fs::create_directories(staging.path, ec) || ec) return ResultT::Err(GltfImportError::OutputWriteFailed);

  GltfImportSummary summary;
  std::vector<std::string> reportLines;
  const std::string rootPath = detail::importRootPath(inputPath, contentRoot);
  const std::string importRootId = "content:" + rootPath;
  reportLines.push_back("gltf_import: " + name);

  std::optional<atlantis::asset_system::AnimationLibraryManifest> previousLibrary;
  if (existingLibraryPath) {
    std::ifstream libIn(*existingLibraryPath, std::ios::binary);
    if (!libIn.is_open()) return ResultT::Err(GltfImportError::LibraryManifestInvalid);
    const std::string libText((std::istreambuf_iterator<char>(libIn)), {});
    auto parsedLib = atlantis::asset_system::parseAnimationLibraryManifest(libText);
    if (parsedLib.isErr()) return ResultT::Err(GltfImportError::LibraryManifestInvalid);
    previousLibrary = std::move(parsedLib.value());
  }

  // Track primary skeleton, palette-sharing groups, and diagnostics across all skinned parts (Spec 0273 A1).
  std::optional<atlantis::asset_system::SkeletonDescriptor> primarySkeleton;
  std::vector<atlantis::asset_system::SkinAssetData> paletteGroupSkins;
  std::vector<atlantis::asset_system::AnimationLibraryPart> libraryParts;
  std::vector<atlantis::asset_system::AnimationImportDiagnostic> animDiagnostics;
  std::optional<atlantis::asset_system::AnimationClipSet> primarySkinnedClips;
  std::string primarySkinnedAnimArtifact;

  for (cgltf_size meshIndex = 0; meshIndex < guard.data->meshes_count; ++meshIndex) {
    const cgltf_mesh& mesh = guard.data->meshes[meshIndex];
    for (cgltf_size primitiveIndex = 0; primitiveIndex < mesh.primitives_count; ++primitiveIndex) {
      const cgltf_primitive& primitive = mesh.primitives[primitiveIndex];
      const PrimitiveAccessors accessors = attributesOf(primitive);
      const cgltf_size vertexCount = accessors.position->count;
      const std::string meshSubKey = detail::meshSubKey(meshIndex, primitiveIndex, keyed);
      std::string base = name + "_mesh_" + std::to_string(meshIndex) + "_" + std::to_string(primitiveIndex);
      if (keyed) {
        base = name + "_" + meshSubKey;
        std::ranges::replace(base, '/', '.');
      }

      // Mesh names are not unique across the file (Bistro's three
      // >65535-vertex meshes are all named "subset_1"), so the logical
      // path is index-based -- always a valid logical path by construction.
      const std::string logicalPath = keyed ? "meshes/" + name + "/" + meshSubKey
                                           : detail::meshLogicalPath(name, meshIndex, primitiveIndex);
      const auto normalizedResult = atlantis::asset_system::normalizeLogicalPath(logicalPath);
      if (normalizedResult.isErr()) return ResultT::Err(GltfImportError::OutputWriteFailed);
      const std::string& normalized = normalizedResult.value();
      const auto meshGuid = detail::deriveImportAssetGuid(importRoot, meshSubKey);
      if (meshGuid.isErr()) return ResultT::Err(meshGuid.error());
      const atlantis::asset_system::AssetId assetId = atlantis::asset_system::assetKey(meshGuid.value());

      const bool suppliedTangents = textured && accessors.tangent != nullptr;
      if (accessors.tangent != nullptr && !suppliedTangents) reportLines.push_back(base + ": upstream TANGENT discarded (D8)");

      std::vector<atlantis::asset_system::VertexTangent> authoredTangents;
      if (suppliedTangents) authoredTangents.reserve(vertexCount);
      std::vector<MeshSourceVertex> vertices;
      vertices.reserve(static_cast<std::size_t>(vertexCount));
      for (cgltf_size v = 0; v < vertexCount; ++v) {
        MeshSourceVertex vertex;
        float position[3];
        float normal[3];
        float uv[2];
        if (cgltf_accessor_read_float(accessors.position, v, position, 3) != 1 ||
            cgltf_accessor_read_float(accessors.normal, v, normal, 3) != 1 ||
            cgltf_accessor_read_float(accessors.texcoord, v, uv, 2) != 1) {
          return ResultT::Err(GltfImportError::OutOfRangeAccessor);
        }
        vertex.positionX = position[0];
        vertex.positionY = position[1];
        vertex.positionZ = position[2];
        vertex.normalX = normal[0];
        vertex.normalY = normal[1];
        vertex.normalZ = normal[2];
        vertex.uvU = uv[0];
        vertex.uvV = uv[1];

        // D7: absent COLOR_0 -> white; present -> RGB read, alpha dropped.
        if (accessors.color != nullptr) {
          float color[4] = {1.0f, 1.0f, 1.0f, 1.0f};
          if (cgltf_accessor_read_float(accessors.color, v, color, 4) != 1) {
            return ResultT::Err(GltfImportError::OutOfRangeAccessor);
          }
          vertex.colorR = color[0];
          vertex.colorG = color[1];
          vertex.colorB = color[2];
        } else {
          vertex.colorR = 1.0f;
          vertex.colorG = 1.0f;
          vertex.colorB = 1.0f;
        }

        const float floats[] = {vertex.positionX, vertex.positionY, vertex.positionZ, vertex.normalX,
                                vertex.normalY,   vertex.normalZ,   vertex.uvU,       vertex.uvV,
                                vertex.colorR,    vertex.colorG,    vertex.colorB};
        for (const float f : floats) {
          if (!std::isfinite(f)) return ResultT::Err(GltfImportError::NonFiniteVertex);
        }
        if (!isNormalInTolerance(vertex.normalX, vertex.normalY, vertex.normalZ)) {
          return ResultT::Err(GltfImportError::NonUnitNormal);
        }
        if (suppliedTangents) {
          float t[4]{};
          if (cgltf_accessor_read_float(accessors.tangent, v, t, 4) != 1 ||
              !isNormalInTolerance(t[0], t[1], t[2]) || (t[3] != 1.0f && t[3] != -1.0f) ||
              std::abs(t[0] * normal[0] + t[1] * normal[1] + t[2] * normal[2]) > 0.01f)
            return ResultT::Err(GltfImportError::TangentGenerationFailed);
          authoredTangents.push_back({t[0], t[1], t[2], t[3]});
        }
        vertices.push_back(vertex);
      }

      const cgltf_size indexCount = primitive.indices->count;
      std::vector<std::uint32_t> indices;
      indices.reserve(static_cast<std::size_t>(indexCount));
      for (cgltf_size i = 0; i < indexCount; ++i) {
        indices.push_back(static_cast<std::uint32_t>(cgltf_accessor_read_index(primitive.indices, i)));
      }

      const cgltf_skin* meshSkin = detail::findSkinForMesh(*guard.data, meshIndex, &animDiagnostics);
      std::vector<atlantis::asset_system::SkinVertexInfluence> skinInfluences;
      if (meshSkin != nullptr) {
        auto infRes = detail::readPrimitiveSkinInfluences(primitive, meshSkin->joints_count);
        if (infRes.isErr()) return ResultT::Err(infRes.error());
        skinInfluences = std::move(infRes.value());
      }

      const std::size_t added = suppliedTangents
          ? 0
          : splitHandednessConflicts(vertices, indices, skinInfluences.empty() ? nullptr : &skinInfluences);
      if (added > 0) {
        const double growth = static_cast<double>(added) / static_cast<double>(vertexCount);
        summary.splitVertices += added;
        summary.meshesSplit += 1;
        if (growth > summary.maxSplitGrowth) {
          summary.maxSplitGrowth = growth;
          summary.maxSplitGrowthMesh = base;
        }
        reportLines.push_back(base + ": handedness split duplicated " + std::to_string(added) + " of " +
                              std::to_string(vertexCount) + " vertices (+" + formatPercent(growth) + ")");
      }

      atlantis::asset_system::TangentGenerationStats tangentStats;
      const auto tangents = suppliedTangents
          ? atlantis::Result<std::vector<atlantis::asset_system::VertexTangent>, atlantis::asset_system::CookError>::Ok(
                std::move(authoredTangents))
          : atlantis::asset_system::generateTangentsU32(vertices, indices, &tangentStats);
      if (tangents.isErr()) return ResultT::Err(GltfImportError::TangentGenerationFailed);
      if (tangentStats.degenerateBasisFallbacks > 0) {
        summary.degenerateFallbackVertices += tangentStats.degenerateBasisFallbacks;
        summary.meshesWithDegenerateFallback += 1;
        reportLines.push_back(base + ": " + std::to_string(tangentStats.degenerateBasisFallbacks) +
                              " vertices took the degenerate-basis axis fallback (ADR-0073 Amendment 2026-09-19)");
      }

      // The u32-indices entry point encodes the real payload directly
      // (Plan 0037 M3) -- no u16 field in between, no >65535 special case.
      const std::vector<std::byte> artifactBytes =
          atlantis::asset_system::encodeMeshArtifactU32FromIndices(assetId, vertices, indices, tangents.value());

      atlantis::asset_system::AssetMetadata metadata;
      metadata.assetGuid = meshGuid.value();
      metadata.assetId = assetId;
      metadata.sourceLogicalPath = normalized;
      metadata.importerVersion = std::string(detail::kImporterToolVersion);
      metadata.assetType = "static_mesh";
      metadata.vertexCount = static_cast<std::uint32_t>(vertices.size());
      metadata.indexCount = static_cast<std::uint32_t>(indices.size());
      metadata.vertexStrideBytes = atlantis::asset_system::kMeshArtifactVertexStrideBytes;
      const std::string metadataText = atlantis::asset_system::serializeAssetMetadata(metadata);

      // Plan 0047 P12: meshes are written here, not cooked, so the importer
      // writes their records; the cook-manifest mode resolves {import_dir}.
      atlantis::asset_system::AssetCatalogRecord record;
      record.guid = meshGuid.value();
      record.assetId = assetId;
      record.type = atlantis::asset_system::CatalogAssetType::Mesh;
      record.source = atlantis::asset_system::CatalogSourceId{atlantis::asset_system::CatalogRoot::Content, rootPath,
                                                              meshSubKey};
      record.artifact = "{import_dir}/" + base + ".amesh";
      record.metadata = "{import_dir}/" + base + ".amesh.meta.txt";
      record.artifactSchema = atlantis::asset_system::kMeshArtifactSchemaVersionU32;
      record.tool = std::string(detail::kImporterToolVersion);
      const std::string fragmentText = atlantis::asset_system::serializeAssetCatalog({record});

      if (!writeBytes(staging.path / (base + ".amesh"), reinterpret_cast<const char*>(artifactBytes.data()),
                      artifactBytes.size()) ||
          !writeBytes(staging.path / (base + ".amesh.meta.txt"), metadataText.data(), metadataText.size()) ||
          !writeBytes(staging.path / (base + ".amesh.catalog.txt"), fragmentText.data(), fragmentText.size())) {
        return ResultT::Err(GltfImportError::OutputWriteFailed);
      }

      // Emit optional companion .askin and .aanim beside .amesh when skin/animation data exist (Spec 0211 / Spec 0273).
      const bool hasSkin = (meshSkin != nullptr && !skinInfluences.empty());
      if (hasSkin) {
        auto skinData = detail::buildSkinAssetData(*guard.data, *meshSkin, assetId, std::move(skinInfluences), &animDiagnostics);
        if (skinData.isErr()) return ResultT::Err(skinData.error());
        auto encodedSkin = atlantis::asset_system::encodeSkinArtifact(skinData.value());
        if (encodedSkin.isErr()) return ResultT::Err(GltfImportError::MalformedGltf);
        if (!writeBytes(staging.path / (base + ".amesh.askin"),
                        reinterpret_cast<const char*>(encodedSkin.value().data()), encodedSkin.value().size())) {
          return ResultT::Err(GltfImportError::OutputWriteFailed);
        }

        // Register part against primary skeleton and assign Tier-1 GPU palette share group.
        auto partSkel = atlantis::asset_system::buildSkeletonDescriptor(name + "_skeleton", skinData.value().joints);
        atlantis::asset_system::AnimationLibraryPart partEntry;
        partEntry.meshAssetGuid = atlantis::asset_system::toString(meshGuid.value());
        partEntry.baseName = base;
        if (!primarySkeleton.has_value()) {
          primarySkeleton = std::move(partSkel);
          paletteGroupSkins.push_back(skinData.value());
          partEntry.paletteShareGroup = 0u;
          partEntry.compatible = true;
          partEntry.jointRemap.resize(primarySkeleton->bones.size());
          for (std::size_t j = 0; j < primarySkeleton->bones.size(); ++j) {
            partEntry.jointRemap[j] = static_cast<std::int32_t>(j);
          }
        } else {
          const auto remap = atlantis::asset_system::computeSkeletonRemap(partSkel, *primarySkeleton);
          partEntry.compatible = remap.compatible;
          partEntry.jointRemap = remap.sourceToTarget;
          if (!remap.compatible && !remap.diagnostics.empty()) {
            partEntry.diagnostic = remap.diagnostics.front().message;
            animDiagnostics.push_back({
                .code = "IncompatiblePartSkeleton",
                .severity = "warning",
                .nodePath = base,
                .message = partEntry.diagnostic,
                .suggestion = "Ensure all character mesh parts share the same bone hierarchy and bind pose.",
            });
          }
          std::optional<std::uint32_t> matchedGroup;
          for (std::uint32_t g = 0; g < paletteGroupSkins.size(); ++g) {
            if (atlantis::asset_system::areSkinsPaletteCompatible(paletteGroupSkins[g], skinData.value())) {
              matchedGroup = g;
              break;
            }
          }
          if (matchedGroup.has_value()) {
            partEntry.paletteShareGroup = *matchedGroup;
          } else {
            partEntry.paletteShareGroup = static_cast<std::uint32_t>(paletteGroupSkins.size());
            paletteGroupSkins.push_back(skinData.value());
          }
        }
        libraryParts.push_back(std::move(partEntry));
        summary.skinnedMeshCount += 1;
      }
      if (guard.data->animations_count > 0) {
        auto clips = detail::extractAnimationClipSet(*guard.data, hasSkin ? meshSkin : nullptr, hasSkin ? nullptr : &mesh);
        if (clips.isErr()) return ResultT::Err(clips.error());
        if (!clips.value().clips.empty()) {
          if (hasSkin && !primarySkinnedClips.has_value()) {
            primarySkinnedClips = clips.value();
            primarySkinnedAnimArtifact = base + ".amesh.aanim";
          }
          auto encodedAnim = atlantis::asset_system::encodeAnimationArtifact(clips.value());
          if (encodedAnim.isErr()) return ResultT::Err(GltfImportError::MalformedGltf);
          if (!writeBytes(staging.path / (base + ".amesh.aanim"),
                          reinterpret_cast<const char*>(encodedAnim.value().data()), encodedAnim.value().size())) {
            return ResultT::Err(GltfImportError::OutputWriteFailed);
          }
        }
      }

      summary.meshCount += 1;
      summary.totalVertices += static_cast<std::uint64_t>(vertices.size());
      summary.totalIndices += static_cast<std::uint64_t>(indexCount);
      if (vertices.size() > 65535) summary.meshesOverU16Range += 1;
      if (accessors.color != nullptr && accessors.color->type == cgltf_type_vec4) {
        reportLines.push_back(base + ": COLOR_0 alpha dropped (D7)");
      }
    }
  }

  reportLines.push_back("meshes: " + std::to_string(summary.meshCount) + ", vertices: " +
                        std::to_string(summary.totalVertices) + ", indices: " + std::to_string(summary.totalIndices) +
                        ", over_u16_range: " + std::to_string(summary.meshesOverU16Range));
  reportLines.push_back("handedness_split: " + std::to_string(summary.splitVertices) + " vertices duplicated in " +
                        std::to_string(summary.meshesSplit) + " meshes; max growth " +
                        formatPercent(summary.maxSplitGrowth) +
                        (summary.maxSplitGrowthMesh.empty() ? "" : " (" + summary.maxSplitGrowthMesh + ")"));
  reportLines.push_back("degenerate_basis_fallback: " + std::to_string(summary.degenerateFallbackVertices) +
                        " vertices in " + std::to_string(summary.meshesWithDegenerateFallback) + " meshes");
  std::vector<std::string> manifestLines;
  const auto materials =
      detail::writeMaterials(*guard.data, contentRoot, staging.path, name, importRoot, importRootId, summary,
                             reportLines, manifestLines, keyed);
  if (materials.isErr()) return ResultT::Err(materials.error());
  const auto scene =
      detail::writeScene(*guard.data, staging.path, name, importRoot, importRootId, summary, reportLines,
                         manifestLines, overlayPtr, keyed);
  if (scene.isErr()) return ResultT::Err(scene.error());
  std::optional<atlantis::asset_system::AnimationClipSet> sceneClipsOpt;
  if (guard.data->animations_count > 0) {
    auto sceneClips = detail::extractAnimationClipSet(*guard.data, nullptr);
    if (sceneClips.isErr()) return ResultT::Err(sceneClips.error());
    summary.animationClipCount = static_cast<std::uint32_t>(sceneClips.value().clips.size());
    if (!sceneClips.value().clips.empty()) {
      auto encodedSceneAnim = atlantis::asset_system::encodeAnimationArtifact(sceneClips.value());
      if (encodedSceneAnim.isErr()) return ResultT::Err(GltfImportError::MalformedGltf);
      if (!writeBytes(staging.path / (name + ".aanim"),
                      reinterpret_cast<const char*>(encodedSceneAnim.value().data()),
                      encodedSceneAnim.value().size())) {
        return ResultT::Err(GltfImportError::OutputWriteFailed);
      }
      sceneClipsOpt = std::move(sceneClips.value());
    }
  }

  // Emit <name>.animlib.json (atlantis.anim_library/1) and animation diagnostics in import_report.txt (Spec 0273 A1).
  if (primarySkeleton.has_value() || sceneClipsOpt.has_value() || primarySkinnedClips.has_value()) {
    atlantis::asset_system::AnimationLibraryManifest lib;
    lib.sourceGuid = atlantis::asset_system::toString(importRoot);
    if (primarySkeleton.has_value()) {
      lib.skeleton = *primarySkeleton;
      summary.skeletonSignature = lib.skeleton.signature;
      summary.paletteShareGroupCount = static_cast<std::uint32_t>(paletteGroupSkins.size());
    }
    lib.parts = std::move(libraryParts);
    if (primarySkinnedClips.has_value()) {
      lib.clips = detail::buildLibraryClipEntries(lib.sourceGuid, lib.skeleton.signature, *primarySkinnedClips, true);
      for (auto& clip : lib.clips) clip.artifactPath = primarySkinnedAnimArtifact;
    } else if (sceneClipsOpt.has_value()) {
      lib.clips = detail::buildLibraryClipEntries(lib.sourceGuid, "", *sceneClipsOpt, false);
      for (auto& clip : lib.clips) clip.artifactPath = name + ".aanim";
    }
    if (guard.data->animations_count > atlantis::asset_system::kMaxAnimationClips) {
      animDiagnostics.push_back({
          .code = "ClipLimitExceeded",
          .severity = "error",
          .nodePath = name,
          .message = "Source contains " + std::to_string(guard.data->animations_count) + " clips (limit " +
                     std::to_string(atlantis::asset_system::kMaxAnimationClips) + ").",
          .suggestion = "Split clips across animation-only glTF files and append via --append-to-library.",
      });
    }
    lib.diagnostics = animDiagnostics;

    if (previousLibrary.has_value()) {
      const auto diff = atlantis::asset_system::reconcileAnimationLibraryReimport(*previousLibrary, lib);
      const std::string diffJson = atlantis::asset_system::serializeAnimationReimportDiff(diff);
      if (!writeBytes(staging.path / (name + ".reimport_diff.json"), diffJson.data(), diffJson.size())) {
        return ResultT::Err(GltfImportError::OutputWriteFailed);
      }
      reportLines.push_back("animation_reimport: skeleton_compatible=" +
                            std::string(diff.skeletonCompatible ? "true" : "false") +
                            ", blocks_publish=" + std::string(diff.blocksPublish ? "true" : "false") +
                            ", diff_entries=" + std::to_string(diff.entries.size()));
    }

    const std::string libJson = atlantis::asset_system::serializeAnimationLibraryManifest(lib);
    if (!writeBytes(staging.path / (name + ".animlib.json"), libJson.data(), libJson.size())) {
      return ResultT::Err(GltfImportError::OutputWriteFailed);
    }
    reportLines.push_back("animation_library: skeleton_signature=" +
                          (lib.skeleton.signature.empty() ? "none" : lib.skeleton.signature) +
                          ", joints=" + std::to_string(lib.skeleton.bones.size()) + "/" +
                          std::to_string(atlantis::asset_system::kMaxSkinJoints) +
                          ", max_influences=4, clips=" + std::to_string(lib.clips.size()) + "/" +
                          std::to_string(atlantis::asset_system::kMaxAnimationClips) +
                          ", skinned_parts=" + std::to_string(lib.parts.size()) +
                          ", palette_share_groups=" + std::to_string(summary.paletteShareGroupCount));
    for (const auto& d : animDiagnostics) {
      reportLines.push_back("animation_diag [" + d.severity + "] " + d.code + " (" + d.nodePath + "): " + d.message);
    }
  }
  std::string manifest =
      "# atlantis_gltf_importer cook manifest (Plan 0037). One atlantis_asset_cooker invocation per\n"
      "# non-comment line, in dependency order (textures, materials, scene). Substitute before running:\n"
      "#   {content_parent} = parent directory of --content-root\n"
      "#   {import_dir}     = this import's output directory\n"
      "#   {cooked_dir}     = the cooked-artifact output directory\n";
  for (const std::string& line : manifestLines) manifest += line + "\n";
  if (!writeBytes(staging.path / "cook_manifest.txt", manifest.data(), manifest.size())) {
    return ResultT::Err(GltfImportError::OutputWriteFailed);
  }

  std::string report;
  for (const std::string& line : reportLines) report += line + "\n";
  if (!writeBytes(staging.path / "import_report.txt", report.data(), report.size())) {
    return ResultT::Err(GltfImportError::OutputWriteFailed);
  }

  // Commit: the (absent or empty) output directory is replaced by the
  // fully-written staging directory in one rename.
  if (fs::exists(outputDir, ec)) fs::remove(outputDir, ec);
  if (!outputDir.parent_path().empty()) fs::create_directories(outputDir.parent_path(), ec);
  fs::rename(staging.path, outputDir, ec);
  if (ec) return ResultT::Err(GltfImportError::OutputWriteFailed);
  staging.committed = true;

  summary.reportLines = std::move(reportLines);
  return ResultT::Ok(std::move(summary));
}

atlantis::Result<GltfImportSummary, GltfImportError> importAnimationOnlyGltf(
    const fs::path& inputPath, const fs::path& contentRoot, const fs::path& targetLibraryPath,
    const fs::path& outputDir, const std::string& name, const atlantis::asset_system::AssetGuid& sourceGuid) {
  using ResultT = atlantis::Result<GltfImportSummary, GltfImportError>;
  std::ifstream targetIn(targetLibraryPath, std::ios::binary);
  if (!targetIn.is_open()) return ResultT::Err(GltfImportError::LibraryManifestInvalid);
  const std::string targetText((std::istreambuf_iterator<char>(targetIn)), {});
  auto targetParsed = atlantis::asset_system::parseAnimationLibraryManifest(targetText);
  if (targetParsed.isErr() || targetParsed.value().skeleton.bones.empty()) {
    return ResultT::Err(GltfImportError::LibraryManifestInvalid);
  }
  atlantis::asset_system::AnimationLibraryManifest merged = std::move(targetParsed.value());

  CgltfDataGuard guard;
  cgltf_options options{};
  const cgltf_result parseResult = cgltf_parse_file(&options, inputPath.string().c_str(), &guard.data);
  if (parseResult == cgltf_result_file_not_found || parseResult == cgltf_result_io_error) {
    return ResultT::Err(GltfImportError::InputUnreadable);
  }
  if (parseResult != cgltf_result_success || guard.data == nullptr) {
    return ResultT::Err(GltfImportError::MalformedGltf);
  }
  std::string contentDir = contentRoot.string();
  if (!contentDir.empty() && contentDir.back() != '/' && contentDir.back() != '\\') contentDir += '/';
  if (cgltf_load_buffers(&options, guard.data, contentDir.c_str()) != cgltf_result_success) {
    return ResultT::Err(GltfImportError::BufferUnreadable);
  }
  if (cgltf_validate(guard.data) != cgltf_result_success) return ResultT::Err(GltfImportError::MalformedGltf);

  std::vector<const cgltf_node*> jointNodes;
  std::vector<atlantis::asset_system::AnimationImportDiagnostic> diags;
  const auto incomingSkel = detail::extractSkeletonForAnimationOnly(*guard.data, name + "_skeleton", jointNodes, &diags);
  const auto remap = atlantis::asset_system::computeSkeletonRemap(incomingSkel, merged.skeleton);
  if (!remap.compatible) return ResultT::Err(GltfImportError::IncompatibleSkeleton);

  auto rawClips = detail::extractAnimationClipSetForNodes(*guard.data, jointNodes);
  if (rawClips.isErr()) return ResultT::Err(rawClips.error());

  atlantis::asset_system::AnimationClipSet remappedSet;
  remappedSet.clips.reserve(rawClips.value().clips.size());
  for (const auto& c : rawClips.value().clips) {
    auto remapped = atlantis::asset_system::remapAnimationClipToSkeleton(c, remap);
    if (!remapped.channels.empty()) remappedSet.clips.push_back(std::move(remapped));
  }

  std::error_code ec;
  if (fs::exists(outputDir, ec) && !fs::is_empty(outputDir, ec)) {
    return ResultT::Err(GltfImportError::OutputDirectoryNotEmpty);
  }
  StagingGuard staging;
  staging.path = outputDir.parent_path() / (outputDir.filename().string() + ".staging");
  fs::remove_all(staging.path, ec);
  fs::create_directories(staging.path, ec);
  if (ec) return ResultT::Err(GltfImportError::OutputWriteFailed);

  if (!remappedSet.clips.empty()) {
    auto encoded = atlantis::asset_system::encodeAnimationArtifact(remappedSet);
    if (encoded.isErr()) return ResultT::Err(GltfImportError::MalformedGltf);
    if (!writeBytes(staging.path / (name + ".aanim"),
                    reinterpret_cast<const char*>(encoded.value().data()), encoded.value().size())) {
      return ResultT::Err(GltfImportError::OutputWriteFailed);
    }
  }

  const std::string srcGuidStr = atlantis::asset_system::toString(sourceGuid);
  auto appendedClips = detail::buildLibraryClipEntries(srcGuidStr, merged.skeleton.signature, remappedSet, true);
  const std::string appendedArtifact = name + ".aanim";
  atlantis::asset_system::AnimationReimportDiff appendDiff;
  appendDiff.skeletonCompatible = true;
  for (auto& clip : appendedClips) {
    clip.artifactPath = appendedArtifact;
    clip.sourceClipIndex = static_cast<std::uint32_t>(merged.clips.size());
    bool replaced = false;
    for (auto& existing : merged.clips) {
      if (existing.sourceKey == clip.sourceKey) {
        const std::int32_t prevIdx = static_cast<std::int32_t>(existing.sourceClipIndex);
        clip.clipId = existing.clipId;
        clip.sourceClipIndex = existing.sourceClipIndex;
        existing = clip;
        appendDiff.entries.push_back({atlantis::asset_system::ClipReimportStatus::Matched, clip.clipId, clip.sourceKey,
                                      clip.name, prevIdx, static_cast<std::int32_t>(clip.sourceClipIndex),
                                      "Updated appended clip."});
        replaced = true;
        break;
      }
    }
    if (!replaced) {
      appendDiff.entries.push_back({atlantis::asset_system::ClipReimportStatus::Added, clip.clipId, clip.sourceKey,
                                    clip.name, -1, static_cast<std::int32_t>(clip.sourceClipIndex),
                                    "Appended animation-only clip onto existing skeleton."});
      merged.clips.push_back(std::move(clip));
    }
  }
  merged.diagnostics.insert(merged.diagnostics.end(), diags.begin(), diags.end());

  const std::string libJson = atlantis::asset_system::serializeAnimationLibraryManifest(merged);
  const std::string diffJson = atlantis::asset_system::serializeAnimationReimportDiff(appendDiff);
  if (!writeBytes(staging.path / (name + ".animlib.json"), libJson.data(), libJson.size()) ||
      !writeBytes(staging.path / (name + ".reimport_diff.json"), diffJson.data(), diffJson.size())) {
    return ResultT::Err(GltfImportError::OutputWriteFailed);
  }

  std::vector<std::string> reportLines;
  reportLines.push_back("animation_only_append: skeleton_signature=" + merged.skeleton.signature +
                        ", appended_clips=" + std::to_string(remappedSet.clips.size()) +
                        ", total_clips=" + std::to_string(merged.clips.size()));
  std::string report;
  for (const std::string& line : reportLines) report += line + "\n";
  if (!writeBytes(staging.path / "import_report.txt", report.data(), report.size())) {
    return ResultT::Err(GltfImportError::OutputWriteFailed);
  }

  if (fs::exists(outputDir, ec)) fs::remove(outputDir, ec);
  if (!outputDir.parent_path().empty()) fs::create_directories(outputDir.parent_path(), ec);
  fs::rename(staging.path, outputDir, ec);
  if (ec) return ResultT::Err(GltfImportError::OutputWriteFailed);
  staging.committed = true;

  GltfImportSummary summary;
  summary.animationClipCount = static_cast<std::uint32_t>(remappedSet.clips.size());
  summary.skeletonSignature = merged.skeleton.signature;
  summary.reportLines = std::move(reportLines);
  return ResultT::Ok(std::move(summary));
}

}  // namespace atlantis::gltf_importer
