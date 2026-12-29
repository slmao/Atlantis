#include "cook_command.h"
#include "dds_parser.h"
#include "guid_mint.h"
#include "physics_cook_command.h"
#include "texture_processing.h"

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_catalog_source.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/cook.h>
#include <atlantis/asset_system/cook_environment.h>
#include <atlantis/asset_system/cook_material.h>
#include <atlantis/asset_system/cook_scene.h>
#include <atlantis/asset_system/cook_texture.h>
#include <atlantis/asset_system/cook_vfx.h>
#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/asset_system/asset_metadata.h>
#include <atlantis/asset_system/environment_artifact.h>
#include <atlantis/asset_system/material_artifact.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/scene_artifact.h>
#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/asset_system/texture_metadata.h>
#include <atlantis/asset_system/logical_path.h>
#include <atlantis/asset_system/material_source.h>
#include <atlantis/asset_system/scene_source.h>
#include <atlantis/asset_system/texture_types.h>

#include <algorithm>
#include <array>
#include <charconv>
#include <filesystem>
#include <functional>
#include <random>
#include <set>

#include <fstream>
#include <iostream>
#include <iterator>
#include <map>
#include <optional>
#include <ranges>
#include <sstream>
#include <string>
#include <string_view>
#include <vector>

// Plan 0016 Section D9, extended by Plan 0025 Milestone 2: the one and only
// stb_image implementation translation unit in this target. It owns both the
// existing stbi_load() PNG path and the new stbi_loadf() Radiance HDR path -- the second
// implementation-macro translation unit in the repository (ADR-0041's
// own "one implementation-macro TU per linking target" Accepted
// Amendment; the first is tests/image_regression/support/png_codec.cpp),
// never linked into the same binary as that one. STB_IMAGE_WRITE_IMPLEMENTATION
// is deliberately NOT defined here -- this tool only ever decodes,
// mirroring cook_command.cpp's own read-only relationship to every other
// authoring source format it already handles.
#define STB_IMAGE_IMPLEMENTATION
#if defined(_MSC_VER)
// stb's own implementation is not warning-clean under this project's
// /W4 /WX policy -- third-party code this project does not own or
// modify, matching png_codec.cpp's own identical, already-established
// suppression scope exactly (narrowly around this one include, not a
// relaxation of atlantis_compiler_warnings itself).
#pragma warning(push, 0)
#endif
#include <stb_image.h>
#if defined(_MSC_VER)
#pragma warning(pop)
#endif

namespace atlantis::tools::asset_cooker {

namespace {

namespace fs = std::filesystem;
using namespace atlantis::asset_system;

constexpr std::string_view kAuthoringExtension = ".mesh.txt";
// Plan 0015 Section D7: mirrors kAuthoringExtension exactly, for the
// scene pipeline's own source-relative-path/output-basename
// computation.
constexpr std::string_view kSceneAuthoringExtension = ".scene.txt";
// Plan 0018 Section P4: mirrors kAuthoringExtension exactly, for the
// material pipeline's own source-relative-path/output-basename
// computation.
constexpr std::string_view kMaterialAuthoringExtension = ".material.txt";
constexpr std::string_view kEnvironmentAuthoringExtension = ".hdr";
constexpr std::string_view kVfxAuthoringExtension = ".vfx.json";

// Computes the source path relative to the asset root, as a forward-
// slash string, purely for CLI convenience (constructing an output file
// name and a default logical-path input). This is never the authority
// on whether the resulting string is a valid logical path --
// cookStaticMesh() (via normalizeLogicalPath(), Plan 0012 Section D9)
// is the sole authority on that, and independently re-validates
// whatever this function returns.
[[nodiscard]] std::string computeRelativePathString(const std::string& sourcePath, const std::string& assetRoot) {
  std::error_code ec;
  const fs::path relative = fs::relative(fs::path(sourcePath), fs::path(assetRoot), ec);
  if (ec) return sourcePath;
  return relative.generic_string();
}

[[nodiscard]] const char* catalogSourceParseErrorMessage(atlantis::asset_system::CatalogSourceParseError error);

// Plan 0047 P7: the GUID a per-asset cook writes. On the command line it
// comes from the catalog source, looked up as assets:<logical path>; on a
// cook-manifest line the importer supplies it as --guid=. Reports and
// returns nullopt on SourceNotInCatalog, CatalogTypeMismatch, an unreadable
// or invalid catalog source, or a malformed --guid=.
[[nodiscard]] std::optional<atlantis::asset_system::AssetGuid> resolveCookGuid(
    const CookCommandRequest& request, atlantis::asset_system::CatalogAssetType expectedType) {
  using atlantis::asset_system::CatalogRoot;

  if (!request.guid.empty()) {
    const auto guid = atlantis::asset_system::parseAssetGuid(request.guid);
    if (guid.isErr()) {
      std::cerr << "atlantis_asset_cooker: --guid is not a canonical, non-nil GUID: " << request.guid << "\n";
      return std::nullopt;
    }
    return guid.value();
  }

  std::ifstream file(request.catalogSourcePath, std::ios::binary);
  if (!file.is_open()) {
    std::cerr << "atlantis_asset_cooker: cannot open catalog source: " << request.catalogSourcePath << "\n";
    return std::nullopt;
  }
  const std::string text((std::istreambuf_iterator<char>(file)), std::istreambuf_iterator<char>());
  const auto catalog = atlantis::asset_system::parseAssetCatalogSource(text);
  if (catalog.isErr()) {
    std::cerr << "atlantis_asset_cooker: invalid catalog source " << request.catalogSourcePath << ": "
              << catalogSourceParseErrorMessage(catalog.error()) << "\n";
    return std::nullopt;
  }

  const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
  const auto logicalPath = normalizeLogicalPath(relativePath);
  const auto source = request.catalogId.empty() ? std::optional<CatalogSourceId>{}
                                                 : parseCatalogSourceId(request.catalogId);
  const atlantis::asset_system::CatalogSourceEntry* entry =
      source ? catalog.value().find(source->root, source->path) :
      logicalPath.isOk() ? catalog.value().find(CatalogRoot::Assets, logicalPath.value()) : nullptr;
  if (entry == nullptr) {
    std::cerr << "atlantis_asset_cooker: SourceNotInCatalog: assets:" << relativePath << " has no entry in "
              << request.catalogSourcePath << "\n";
    return std::nullopt;
  }
  if (entry->type != expectedType) {
    std::cerr << "atlantis_asset_cooker: CatalogTypeMismatch: assets:" << relativePath << " is cataloged as "
              << atlantis::asset_system::toString(entry->type) << ", cooked as "
              << atlantis::asset_system::toString(expectedType) << "\n";
    return std::nullopt;
  }
  return entry->guid;
}

[[nodiscard]] std::string stripAuthoringExtension(const std::string& relativePath, std::string_view extension) {
  if (relativePath.size() > extension.size() &&
      relativePath.compare(relativePath.size() - extension.size(), extension.size(), extension) == 0) {
    return relativePath.substr(0, relativePath.size() - extension.size());
  }
  return relativePath;
}

[[nodiscard]] const char* cookErrorMessage(CookError error) {
  switch (error) {
    case CookError::SourceFileUnreadable:
      return "source file unreadable";
    case CookError::SourceParseFailed:
      return "source parse failed";
    case CookError::LogicalPathInvalid:
      return "logical path invalid";
    case CookError::ArtifactWriteFailed:
      return "artifact write failed";
    case CookError::MetadataWriteFailed:
      return "metadata write failed";
    case CookError::DegenerateTangentBasis:
      return "degenerate tangent basis";
    case CookError::TangentHandednessConflict:
      return "tangent handedness conflict";
  }
  return "unknown cook error";
}

// Plan 0016 Section D9: mirrors cookErrorMessage()'s own role and shape
// exactly, for TextureCookError.
[[nodiscard]] const char* textureCookErrorMessage(TextureCookError error) {
  switch (error) {
    case TextureCookError::InvalidLookLut: return "invalid display-linear 33-cubed LUT";
    case TextureCookError::ZeroDimension:
      return "zero width or height";
    case TextureCookError::DimensionExceedsMaximum:
      return "dimension exceeds maximum";
    case TextureCookError::SourceOverflow:
      return "pixel data size overflow";
    case TextureCookError::LogicalPathInvalid:
      return "logical path invalid";
    case TextureCookError::AtomicWriteFailed:
      return "atomic write failed";
    case TextureCookError::NonAlignedDimensions:
      return "compressed base-mip width/height not a multiple of 4";
    case TextureCookError::BlockDataSizeMismatch:
      return "texture payload byte count does not match the mip chain's byte count";
    case TextureCookError::InvalidMipCount:
      return "mip count is 0 or exceeds the dimensions' full mip chain";
    case TextureCookError::InvalidArrayLayerCount:
      return "array layer count must be in 1..64";
  }
  return "unknown texture cook error";
}

// Plan 0015 Section D7: mirrors cookErrorMessage()'s own role and
// shape exactly, for SceneCookError.
[[nodiscard]] const char* sceneCookErrorMessage(SceneCookError error) {
  switch (error) {
    case SceneCookError::SourceFileUnreadable:
      return "source file unreadable";
    case SceneCookError::SourceParseFailed:
      return "source parse failed";
    case SceneCookError::EmptyScene:
      return "scene has no nodes";
    case SceneCookError::DuplicateNodeId:
      return "duplicate node_id";
    case SceneCookError::UndeclaredParentReference:
      return "parent references an undeclared node_id";
    case SceneCookError::ParentCycle:
      return "parent chain contains a cycle";
    case SceneCookError::UndeclaredActiveCameraReference:
      return "active_camera references an undeclared node_id";
    case SceneCookError::ActiveCameraMissingCamera:
      return "active_camera node has no camera fields";
    case SceneCookError::NonFiniteValue:
      return "non-finite authored value";
    case SceneCookError::NilEntityGuid:
      return "a node's guid= is nil";
    case SceneCookError::DuplicateEntityGuid:
      return "two nodes share one guid=";
    case SceneCookError::ArtifactWriteFailed:
      return "artifact write failed";
    case SceneCookError::MetadataWriteFailed:
      return "metadata write failed";
    case SceneCookError::NotRepresentableInSource:  // Plan 0065 P1: in-memory cook only
      return "document not representable in scene source";
    case SceneCookError::NodeCountOutOfRange:
      return "scene node count exceeds artifact capacity";
  }
  return "unknown scene cook error";
}

// The stamp is a disposable completion marker, not valuable data --
// written last, after both real files are already atomically in place
// (Plan 0012 Section D4), but its own write does not need D10's
// temp-then-rename treatment: if this write fails or is interrupted,
// CMake simply sees a missing/stale stamp and re-cooks next time,
// which is always safe. Shared by both cook modes (mesh and scene) --
// unlike the file-format helpers this codebase otherwise duplicates
// per translation unit, this is the same file cooperating with itself,
// not a cross-module boundary.
[[nodiscard]] bool writeStamp(const std::string& stampPath) {
  if (stampPath.empty()) return true;
  std::ofstream stamp(stampPath, std::ios::binary | std::ios::trunc);
  if (!stamp.is_open()) return false;
  stamp << "ok\n";
  return true;
}

// Temp-then-rename, so a reader never sees a half-written file.
[[nodiscard]] bool writeFileReplacing(const fs::path& path, const std::string& text) {
  const fs::path temp = path.string() + ".tmp";
  {
    std::error_code ec;
    fs::create_directories(path.parent_path(), ec);
    std::ofstream out(temp, std::ios::binary | std::ios::trunc);
    out << text;
    out.flush();
    if (!out.good()) return false;
  }
  std::error_code ec;
  fs::rename(temp, path, ec);
  return !ec;
}

[[nodiscard]] std::optional<std::string> readTextFile(const fs::path& path) {
  std::ifstream file(path, std::ios::binary);
  if (!file.is_open()) return std::nullopt;
  std::string text((std::istreambuf_iterator<char>(file)), std::istreambuf_iterator<char>());
  if (file.bad()) return std::nullopt;
  return text;
}

// Plan 0047 P12's source_schema table: the source grammar version a cook
// reads. Textures, environments and imported meshes have none.
constexpr std::uint32_t kMeshSourceSchema = 3;
constexpr std::uint32_t kSceneSourceSchema = 7;
constexpr std::uint32_t kMaterialSourceSchema = 10;
constexpr std::uint32_t kMappedMaterialSourceSchema = 11;
constexpr std::uint32_t kOcclusionMaterialSourceSchema = 12;

// The mesh format is the one with two schemas (u16 and u32 indices), so a
// mesh record reads its schema back from the artifact the cook wrote.
[[nodiscard]] std::optional<std::uint32_t> meshArtifactSchema(const fs::path& artifactPath) {
  const auto text = readTextFile(artifactPath);
  if (!text) return std::nullopt;
  const std::vector<std::byte> bytes(reinterpret_cast<const std::byte*>(text->data()),
                                     reinterpret_cast<const std::byte*>(text->data()) + text->size());
  const auto header = peekMeshArtifactHeader(bytes);
  if (header.isErr()) return std::nullopt;
  return header.value().schemaVersion;
}

[[nodiscard]] std::string absoluteLocation(const fs::path& path) {
  return fs::absolute(path).lexically_normal().generic_string();
}

// Plan 0047 P12 / ADR-0098 D2: the one-record fragment every cook writes
// beside its artifact, <artifact>.catalog.txt, with absolute locations.
// dependencies are the GUIDs the cooked source references.
[[nodiscard]] bool writeCookFragment(const CookCommandRequest& request, CatalogAssetType type, const AssetGuid& guid,
                                     const fs::path& artifactPath, const fs::path& metadataPath,
                                     std::uint32_t artifactSchema, std::optional<std::uint32_t> sourceSchema,
                                     std::vector<AssetGuid> dependencies) {
  AssetCatalogRecord record;
  record.guid = guid;
  record.assetId = assetKey(guid);
  record.type = type;
  if (!request.catalogId.empty()) {
    const auto id = parseCatalogSourceId(request.catalogId);
    if (!id) {
      std::cerr << "atlantis_asset_cooker: --catalog-id is not <root>:<path>[#<sub-key>]: " << request.catalogId
                << "\n";
      return false;
    }
    record.source = *id;
  } else {
    const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
    const auto logicalPath = normalizeLogicalPath(relativePath);
    if (logicalPath.isErr()) {
      std::cerr << "atlantis_asset_cooker: invalid logical path for the catalog fragment: " << relativePath << "\n";
      return false;
    }
    record.source = CatalogSourceId{CatalogRoot::Assets, logicalPath.value(), ""};
  }
  record.artifact = absoluteLocation(artifactPath);
  record.metadata = absoluteLocation(metadataPath);
  record.artifactSchema = artifactSchema;
  record.sourceSchema = sourceSchema;
  record.tool = std::string(kImporterVersion);
  record.dependencies = std::move(dependencies);
  const fs::path fragmentPath = artifactPath.string() + ".catalog.txt";
  if (!writeFileReplacing(fragmentPath, serializeAssetCatalog({record}))) {
    std::cerr << "atlantis_asset_cooker: failed to write catalog fragment: " << fragmentPath.string() << "\n";
    return false;
  }
  return true;
}

[[nodiscard]] std::vector<AssetGuid> sceneDependencies(const ParsedSceneSource& scene) {
  std::vector<AssetGuid> dependencies;
  if (scene.environment) dependencies.push_back(*scene.environment);
  for (const ParsedSceneNode& node : scene.nodes) {
    if (node.meshAsset) dependencies.push_back(*node.meshAsset);
    if (node.materialAsset) dependencies.push_back(*node.materialAsset);
    if (node.camera && node.camera->lookLutAsset) dependencies.push_back(*node.camera->lookLutAsset);
  }
  return dependencies;
}

// The texture GUIDs a material source references.
[[nodiscard]] std::optional<ParsedMaterialSource> readMaterialSource(const std::string& sourcePath) {
  const auto text = readTextFile(sourcePath);
  if (!text) return std::nullopt;
  auto parsed = parseMaterialSource(*text);
  if (parsed.isErr()) return std::nullopt;
  return std::move(parsed.value());
}

[[nodiscard]] bool validManagedMapRoles(const CookCommandRequest& request, const ParsedMaterialSource& material) {
  if (request.catalogSourcePath.empty()) return !material.metallicRoughnessMapAsset && !material.occlusionMapAsset;
  const auto text = readTextFile(request.catalogSourcePath);
  if (!text) return false;
  const auto source = parseAssetCatalogSource(*text);
  if (source.isErr()) return false;
  const auto isPacked = [&](const AssetGuid& id) {
    const auto* entry = source.value().find(id);
    return entry && entry->type == CatalogAssetType::Texture &&
        isMetallicRoughnessSource(entry->root, entry->path, {});
  };
  const auto isOcclusion = [&](const AssetGuid& id) {
    const auto* entry = source.value().find(id);
    return entry && entry->type == CatalogAssetType::Texture && isOcclusionSource(entry->root, entry->path, {});
  };
  const auto reserved = [&](const AssetGuid& id) { return isPacked(id) || isOcclusion(id); };
  const auto validDataMap = [&](const AssetGuid& id, auto managedRolePredicate) {
    const auto* entry = source.value().find(id);
    if (!entry || entry->type != CatalogAssetType::Texture) return false;
    if (isManagedTextureSource(entry->root, entry->path, {})) {
      return managedRolePredicate(entry->root, entry->path, {});
    }
    // Spec 0288 / ADR 0325: standalone root=assets textures (including shared packed ARM/ORM)
    // may bind to metallicRoughnessMapAsset and/or occlusionMapAsset; Runtime validates UNORM.
    return entry->root == CatalogRoot::Assets;
  };
  return !reserved(material.textureAsset) &&
      (!material.normalMapAsset || !reserved(*material.normalMapAsset)) &&
      (!material.emissiveTextureAsset || !reserved(*material.emissiveTextureAsset)) &&
      (!material.macroTintMapAsset || !reserved(*material.macroTintMapAsset)) &&
      (!material.layerAlbedoHeightAtlasAsset || !reserved(*material.layerAlbedoHeightAtlasAsset)) &&
      (!material.layerNormalAtlasAsset || !reserved(*material.layerNormalAtlasAsset)) &&
      (!material.layerArmAtlasAsset || !reserved(*material.layerArmAtlasAsset)) &&
      (!material.splatWeightMap1Asset || !reserved(*material.splatWeightMap1Asset)) &&
      (!material.layerAlbedoHeightArrayAsset || !reserved(*material.layerAlbedoHeightArrayAsset)) &&
      (!material.layerNormalArrayAsset || !reserved(*material.layerNormalArrayAsset)) &&
      (!material.layerArmArrayAsset || !reserved(*material.layerArmArrayAsset)) &&
      (!material.metallicRoughnessMapAsset ||
       validDataMap(*material.metallicRoughnessMapAsset,
                    [](CatalogRoot r, std::string_view p, std::string_view s) {
                      return isMetallicRoughnessSource(r, p, s);
                    })) &&
      (!material.occlusionMapAsset ||
       validDataMap(*material.occlusionMapAsset,
                    [](CatalogRoot r, std::string_view p, std::string_view s) {
                      return isOcclusionSource(r, p, s);
                    }));
}

// Where a per-asset cook writes its artifact -- the same names each cook
// mode computes.
[[nodiscard]] fs::path cookArtifactPath(const CookCommandRequest& request) {
  const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
  const fs::path outputDir(request.outputDir);
  switch (request.kind) {
    case AssetKind::StaticMesh:
      return outputDir / (stripAuthoringExtension(relativePath, kAuthoringExtension) + ".amesh");
    case AssetKind::Scene:
      return outputDir / (stripAuthoringExtension(relativePath, kSceneAuthoringExtension) + ".ascene");
    case AssetKind::Material:
      return outputDir / (stripAuthoringExtension(relativePath, kMaterialAuthoringExtension) + ".amaterial");
    case AssetKind::Texture:
    case AssetKind::TextureArray:
      return outputDir / (fs::path(request.stampPath).stem().string() + ".atex");
    case AssetKind::Environment:
      return outputDir / (fs::path(request.stampPath).stem().string() + ".aenv");
    case AssetKind::Vfx:
      return outputDir / (stripAuthoringExtension(relativePath, kVfxAuthoringExtension) + ".avfx");
    case AssetKind::CookManifest:
    case AssetKind::MintGuid:
    case AssetKind::Lookup:
    case AssetKind::AssembleCatalog:
    case AssetKind::CookPhysics:
      break;
  }
  return {};
}

[[nodiscard]] int runCookMeshMode(const CookCommandRequest& request) {
  const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
  const std::string base = stripAuthoringExtension(relativePath, kAuthoringExtension);

  const fs::path artifactPath = fs::path(request.outputDir) / (base + ".amesh");
  const fs::path metadataPath = fs::path(request.outputDir) / (base + ".amesh.meta.txt");

  const auto guid = resolveCookGuid(request, atlantis::asset_system::CatalogAssetType::Mesh);
  if (!guid) return 1;
  const auto result =
      cookStaticMesh(request.sourcePath, relativePath, *guid, artifactPath.string(), metadataPath.string());
  if (result.isErr()) {
    std::cerr << "atlantis_asset_cooker: cook failed: " << cookErrorMessage(result.error()) << "\n";
    return 1;
  }
  const auto meshSchema = meshArtifactSchema(artifactPath);
  if (!meshSchema) {
    std::cerr << "atlantis_asset_cooker: cannot read the cooked mesh's schema: " << artifactPath.string() << "\n";
    return 1;
  }
  if (!writeCookFragment(request, CatalogAssetType::Mesh, *guid, artifactPath, metadataPath, *meshSchema,
                         kMeshSourceSchema, {})) {
    return 1;
  }

  if (!writeStamp(request.stampPath)) {
    std::cerr << "atlantis_asset_cooker: failed to write stamp file: " << request.stampPath << "\n";
    return 1;
  }

  return 0;
}

// Plan 0015 Section D7: mirrors runCookMeshMode()'s own shape exactly.
// No logicalPathInput parameter -- cookScene() takes none (a scene has
// no AssetId of its own, D2); relativePath is only needed here to
// compute the output basename, not passed into cookScene() at all.
[[nodiscard]] int runCookSceneMode(const CookCommandRequest& request) {
  const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
  const std::string base = stripAuthoringExtension(relativePath, kSceneAuthoringExtension);

  const fs::path artifactPath = fs::path(request.outputDir) / (base + ".ascene");
  const fs::path metadataPath = fs::path(request.outputDir) / (base + ".ascene.meta.txt");

  const auto guid = resolveCookGuid(request, atlantis::asset_system::CatalogAssetType::Scene);
  if (!guid) return 1;
  const auto text = readTextFile(request.sourcePath);
  if (!text) {
    std::cerr << "atlantis_asset_cooker: cannot read scene source: " << request.sourcePath << "\n";
    return 1;
  }
  const auto cooked = cookSceneSource(*text, *guid);
  if (cooked.isErr()) {
    std::cerr << "atlantis_asset_cooker: cook failed: " << sceneCookErrorMessage(cooked.error()) << "\n";
    return 1;
  }
  const auto parsed = parseSceneSource(*text);
  if (parsed.isErr()) return 1;
  const auto environment = parsed.value().environment;
  auto lookRefs = parsed.value().nodes | std::views::filter([](const auto& node) {
    return node.camera && node.camera->lookLutAsset;
  });
  if (environment || !lookRefs.empty()) {
    const auto catalogText = readTextFile(request.catalogSourcePath);
    const auto catalog = catalogText ? std::optional{parseAssetCatalogSource(*catalogText)} : std::nullopt;
    const auto* record = environment && catalog && catalog->isOk() ? catalog->value().find(*environment) : nullptr;
    if (environment && (!record || record->type != CatalogAssetType::Environment)) {
      std::cerr << "atlantis_asset_cooker: scene environment " << toString(*environment)
                << " is not an Environment in the catalog source\n";
      return 1;
    }
    for (const auto& node : lookRefs) {
      const auto& tableId = *node.camera->lookLutAsset;
      const auto* table = catalog && catalog->isOk() ? catalog->value().find(tableId) : nullptr;
      if (!table || table->type != CatalogAssetType::Texture || fs::path(table->path).extension() != ".cube") {
        std::cerr << "atlantis_asset_cooker: camera look LUT " << toString(tableId)
                  << " is not a .cube Texture in the catalog source\n";
        return 1;
      }
    }
  }
  const auto written = writeCookedScene(cooked.value(), artifactPath.string(), metadataPath.string());
  if (written.isErr()) {
    std::cerr << "atlantis_asset_cooker: cook failed: " << sceneCookErrorMessage(written.error()) << "\n";
    return 1;
  }
  const bool localShadow = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.light && node.light->castLocalShadow;
  });
  const bool planarReflection = std::ranges::any_of(parsed.value().nodes, [](const auto& node) { return node.planarReflection; });
  const bool shadowGrade = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.camera && !node.camera->shadowGrade.isDefault();
  });
  const bool shadowPcf = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.light && node.light->shadowPcf;
  });
  const bool shadowCoverage = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.light && node.light->needsShadowCoverageVersion();
  });
  const bool shadowDepthOffset = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.light && node.light->shadowDepthOffset != 0.0f;
  });
  const bool ambientOcclusion = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.camera && node.camera->ambientOcclusion;
  });
  const bool temporalAntialiasing = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.camera && node.camera->temporalAntialiasing;
  });
  const bool screenSpaceDiffuseGi = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.camera && node.camera->screenSpaceDiffuseGi;
  });
  const bool lookLut = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.camera && node.camera->hasLookLutSettings();
  });
  const bool depthOfField = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.camera && !node.camera->depthOfField.isDefault();
  });
  const bool cameraLens = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.camera && !node.camera->lens.isDefault();
  });
  const bool ambientOcclusionParams = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.camera && !node.camera->ambientOcclusionParams.isDefault();
  });
  const bool shadowCascades = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return node.light && node.light->shadowCascadeDistance != 0.0f;
  });
  const bool areaLightsOrEmissive = std::ranges::any_of(parsed.value().nodes, [](const auto& node) {
    return (node.light && node.light->kind == DecodedLightKind::Area) ||
           (node.meshAsset && !node.emissiveOverride.isDefault());
  });
  const auto sourceSchema = areaLightsOrEmissive ? kSceneAreaLightEmissiveSourceVersion
                          : shadowCascades ? kSceneShadowCascadesSourceVersion
                          : ambientOcclusionParams ? kSceneAmbientOcclusionParamsSourceVersion
                          : cameraLens ? kSceneLensSourceVersion
                          : shadowPcf ? kSceneShadowPcfSourceVersion
                          : parsed.value().blackSkyBackground ? kSceneBlackSkySourceVersion
                          : shadowCoverage ? kSceneShadowCoverageSourceVersion
                           : depthOfField ? kSceneDepthOfFieldSourceVersion : lookLut ? kSceneLookLutSourceVersion : screenSpaceDiffuseGi ? kSceneScreenSpaceDiffuseGiSourceVersion
                           : temporalAntialiasing ? kSceneTemporalAntialiasingSourceVersion
                           : ambientOcclusion ? kSceneAmbientOcclusionSourceVersion
                           : shadowDepthOffset ? kSceneShadowDepthOffsetSourceVersion
      : shadowGrade ? kSceneShadowGradeSourceVersion : planarReflection ? kScenePlanarReflectionSourceVersion : localShadow ? kSceneLocalShadowSourceVersion
      : (environment ? kSceneEnvironmentSourceVersion : kSceneSourceSchema);
  if (!writeCookFragment(request, CatalogAssetType::Scene, *guid, artifactPath, metadataPath,
                         sceneArtifactSchema(environment.has_value(), localShadow, planarReflection, shadowGrade, shadowDepthOffset, ambientOcclusion, temporalAntialiasing, screenSpaceDiffuseGi, lookLut, depthOfField, shadowCoverage, parsed.value().blackSkyBackground, shadowPcf, cameraLens, ambientOcclusionParams, shadowCascades, areaLightsOrEmissive),
                         sourceSchema,
                         sceneDependencies(parsed.value()))) {
    return 1;
  }

  if (!writeStamp(request.stampPath)) {
    std::cerr << "atlantis_asset_cooker: failed to write stamp file: " << request.stampPath << "\n";
    return 1;
  }

  return 0;
}

// Plan 0016 Section D9: matches runCookMeshMode()/runCookSceneMode()'s
// own overall shape (decode -> cook -> stamp), with one disclosed
// deviation from D9's own literal "strip a fixed authoring extension"
// output-path description. Unlike mesh/scene, the same source PNG must
// be cook-able TWICE, under two different NAMEs/color spaces (Plan 0016
// Section D8's own explicit "NAME, not SOURCE, is the per-artifact
// identity key" requirement -- the mechanism the textured fixture's own
// two textures, Milestone 9, need) -- a source-relative-path-derived
// output basename cannot support that without one cook silently
// overwriting the other's artifact. The output basename is therefore
// derived from --stamp='s own filename stem instead, which
// atlantis_add_texture_asset() (asset_system/CMakeLists.txt, already
// committed in Milestone 6) already keys by NAME (<name>.stamp) to
// exactly match this function's own <name>.atex/<name>.atex.meta.txt
// expectation -- no CMake change was needed to make this line up.
// relativePath (the source's own asset-root-relative path) is still
// used for cookTexture()'s own logicalPathInput, unchanged from every
// other cook mode's own convention.
[[nodiscard]] const char* ddsParseErrorMessage(atlantis::asset_cooker::DdsParseError error) {
  using atlantis::asset_cooker::DdsParseError;
  switch (error) {
    case DdsParseError::MalformedHeader:
      return "malformed DDS header";
    case DdsParseError::UnsupportedFormat:
      return "DDS file is not a 2D BC7 texture (DXGI 99/100, or legacy fourCC 'BC7')";
    case DdsParseError::Truncated:
      return "DDS file truncated before its claimed base-mip bytes";
    case DdsParseError::NonAlignedDimensions:
      return "BC7 base-mip width/height not a multiple of 4";
  }
  return "unknown DDS parse error";
}

// Spec 0038/Plan 0038 Milestone 2: the BC7 cook path -- a .dds source is
// parsed (header only, blocks passed through verbatim, never decoded) and
// funneled into cookTextureBc7(). The DDS file's own DXGI format decides
// the color space, with one exception (Spec 0046 Q8, ruled 2026-09-26):
// --color-space=srgb cooks a BC7_UNORM (DXGI 99) file as sRGB -- the
// importer's flag for a texture used as colour; the blocks are identical,
// only the view format changes. Any other value, or none, leaves the file's
// own tag in force.
[[nodiscard]] int runCookTextureDdsMode(const CookCommandRequest& request) {
  using atlantis::asset_system::cookTextureAstc4x4;
  using atlantis::asset_system::cookTextureBc7;

  const auto targetFormatRes = resolveTextureTargetFormat(request.textureFormat, request.targetPlatform);
  if (targetFormatRes.isErr()) {
    std::cerr << "atlantis_asset_cooker: " << targetFormatRes.error() << "\n";
    return 1;
  }
  if (targetFormatRes.value() == TextureTargetFormat::Astc4x4) {
    // Spec 0329 R4: pre-compressed BC7 .dds sources cannot be transcoded to ASTC 4x4,
    // except the importer's synthetic 4x4 white fallback texture which is synthesized cleanly.
    if (request.catalogId.ends_with("#fallback/white")) {
      const auto guid = resolveCookGuid(request, atlantis::asset_system::CatalogAssetType::Texture);
      if (!guid) return 1;
      const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
      const std::string base = fs::path(request.stampPath).stem().string();
      const fs::path artifactPath = fs::path(request.outputDir) / (base + ".atex");
      const fs::path metadataPath = fs::path(request.outputDir) / (base + ".atex.meta.txt");
      const std::array<std::uint8_t, 4 * 4 * 4> whiteRgba = [] {
        std::array<std::uint8_t, 64> a{};
        a.fill(255U);
        return a;
      }();
      const auto chain = generateMipChainRgba8(whiteRgba.data(), 4U, 4U, TextureColorSpace::Srgb,
                                               TextureUsage::Color, request.generateMips);
      const auto encoded = encodeAstc4x4MipChain(chain, TextureColorSpace::Srgb, TextureUsage::Color);
      if (encoded.isErr()) {
        std::cerr << "atlantis_asset_cooker: ASTC 4x4 encode failed: " << encoded.error() << "\n";
        return 1;
      }
      const auto cooked = cookTextureAstc4x4(encoded.value().data(), encoded.value().size(), 4U, 4U, chain.mipCount,
                                             TextureColorSpace::Srgb, relativePath, *guid, artifactPath, metadataPath);
      if (cooked.isErr()) {
        std::cerr << "atlantis_asset_cooker: cook failed: " << textureCookErrorMessage(cooked.error()) << "\n";
        return 1;
      }
      if (!writeCookFragment(request, CatalogAssetType::Texture, *guid, artifactPath, metadataPath,
                             kAstc4x4TextureArtifactSchemaVersion, std::nullopt, {})) {
        return 1;
      }
      return writeStamp(request.stampPath) ? 0 : 1;
    }
    std::cerr << "atlantis_asset_cooker: cannot cook pre-compressed BC7 .dds source for astc4x4 target: "
              << request.sourcePath << " (supply an uncompressed PNG/JPG source instead)\n";
    return 1;
  }

  std::ifstream file(request.sourcePath, std::ios::binary);
  if (!file.is_open()) {
    std::cerr << "atlantis_asset_cooker: failed to open DDS source: " << request.sourcePath << "\n";
    return 1;
  }
  std::vector<std::uint8_t> ddsBytes((std::istreambuf_iterator<char>(file)), std::istreambuf_iterator<char>());
  if (file.bad()) {
    std::cerr << "atlantis_asset_cooker: failed to read DDS source: " << request.sourcePath << "\n";
    return 1;
  }

  const auto parsed = atlantis::asset_cooker::parseDdsBc7(ddsBytes.data(), ddsBytes.size());
  if (parsed.isErr()) {
    std::cerr << "atlantis_asset_cooker: " << ddsParseErrorMessage(parsed.error())
              << ": " << request.sourcePath << "\n";
    return 1;
  }
  const atlantis::asset_cooker::DdsBc7Image& image = parsed.value();

  const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
  const std::string base = fs::path(request.stampPath).stem().string();
  const fs::path artifactPath = fs::path(request.outputDir) / (base + ".atex");
  const fs::path metadataPath = fs::path(request.outputDir) / (base + ".atex.meta.txt");

  // Spec 0045: the whole chain the DDS carries, passed through verbatim.
  const bool srgb = image.srgb || request.colorSpace == "srgb";
  const auto guid = resolveCookGuid(request, atlantis::asset_system::CatalogAssetType::Texture);
  if (!guid) return 1;
  const auto result = cookTextureBc7(image.blockBytes.data(), image.blockBytes.size(), image.width, image.height,
                                     image.mipCount,
                                     srgb ? atlantis::asset_system::TextureColorSpace::Srgb
                                          : atlantis::asset_system::TextureColorSpace::Unorm,
                                     relativePath, *guid, artifactPath, metadataPath);
  if (result.isErr()) {
    std::cerr << "atlantis_asset_cooker: cook failed: " << textureCookErrorMessage(result.error()) << "\n";
    return 1;
  }
  if (!writeCookFragment(request, CatalogAssetType::Texture, *guid, artifactPath, metadataPath,
                         kTextureArtifactSchemaVersion, std::nullopt, {})) {
    return 1;
  }

  if (!writeStamp(request.stampPath)) {
    std::cerr << "atlantis_asset_cooker: failed to write stamp file: " << request.stampPath << "\n";
    return 1;
  }

  return 0;
}

[[nodiscard]] int cookTextureArrayFromSlicePaths(const CookCommandRequest& request,
                                                 const std::vector<fs::path>& slicePaths,
                                                 const std::string& logicalPath, const AssetGuid& guid,
                                                 const fs::path& artifactPath, const fs::path& metadataPath,
                                                 bool writeFragmentAndStamp) {
  using atlantis::asset_system::cookTextureArray;
  using atlantis::asset_system::TextureColorSpace;
  using atlantis::asset_system::TextureDataLayout;

  if (slicePaths.empty() || slicePaths.size() > kMaxTextureArrayLayers) {
    std::cerr << "atlantis_asset_cooker: texture array requires 1.." << kMaxTextureArrayLayers << " slices (got "
              << slicePaths.size() << ")\n";
    return 1;
  }

  TextureColorSpace colorSpace = TextureColorSpace::Unorm;
  if (request.colorSpace == "srgb") {
    colorSpace = TextureColorSpace::Srgb;
  } else if (request.colorSpace == "unorm") {
    colorSpace = TextureColorSpace::Unorm;
  } else {
    std::cerr << "atlantis_asset_cooker: unrecognized --color-space value: " << request.colorSpace << "\n";
    return 1;
  }

  const auto targetFormatRes = resolveTextureTargetFormat(request.textureFormat, request.targetPlatform);
  if (targetFormatRes.isErr()) {
    std::cerr << "atlantis_asset_cooker: " << targetFormatRes.error() << "\n";
    return 1;
  }
  TextureTargetFormat effectiveFormat = targetFormatRes.value();

  TextureUsage usage = (colorSpace == TextureColorSpace::Srgb) ? TextureUsage::Color : TextureUsage::Data;
  if (!request.textureUsage.empty()) {
    if (request.textureUsage == "color") {
      usage = TextureUsage::Color;
    } else if (request.textureUsage == "normal") {
      usage = TextureUsage::Normal;
    } else if (request.textureUsage == "data") {
      usage = TextureUsage::Data;
    } else {
      std::cerr << "atlantis_asset_cooker: unrecognized --texture-usage value: " << request.textureUsage << "\n";
      return 1;
    }
  }

  std::uint32_t expectedWidth = 0;
  std::uint32_t expectedHeight = 0;
  std::uint32_t expectedMipCount = 1;
  std::int32_t firstChannelsInFile = 4;
  std::vector<std::uint8_t> combinedBytes;

  for (std::size_t sliceIdx = 0; sliceIdx < slicePaths.size(); ++sliceIdx) {
    int width = 0;
    int height = 0;
    int channelsInFile = 0;
    unsigned char* decoded = stbi_load(slicePaths[sliceIdx].string().c_str(), &width, &height, &channelsInFile, 4);
    if (decoded == nullptr) {
      std::cerr << "atlantis_asset_cooker: failed to decode slice " << sliceIdx << ": "
                << slicePaths[sliceIdx].string() << "\n";
      return 1;
    }
    const auto uWidth = static_cast<std::uint32_t>(width);
    const auto uHeight = static_cast<std::uint32_t>(height);
    if (sliceIdx == 0) {
      expectedWidth = uWidth;
      expectedHeight = uHeight;
      firstChannelsInFile = channelsInFile;
      if (effectiveFormat != TextureTargetFormat::Rgba8 &&
          (uWidth < 4U || uHeight < 4U || (uWidth % 4U) != 0U || (uHeight % 4U) != 0U)) {
        if (request.strictCompression) {
          stbi_image_free(decoded);
          std::cerr << "atlantis_asset_cooker: cook failed: "
                    << textureCookErrorMessage(TextureCookError::NonAlignedDimensions) << " (" << uWidth << "x"
                    << uHeight << ")\n";
          return 1;
        }
        std::cerr << "atlantis_asset_cooker: warning: non-4-aligned dimensions (" << uWidth << "x" << uHeight
                  << "); falling back to rgba8\n";
        effectiveFormat = TextureTargetFormat::Rgba8;
      }
    } else if (uWidth != expectedWidth || uHeight != expectedHeight) {
      stbi_image_free(decoded);
      std::cerr << "atlantis_asset_cooker: texture array slice " << sliceIdx << " dimensions (" << uWidth << "x"
                << uHeight << ") mismatch slice 0 (" << expectedWidth << "x" << expectedHeight << "): "
                << slicePaths[sliceIdx].string() << "\n";
      return 1;
    }

    const MipChainRgba8 chain =
        generateMipChainRgba8(decoded, uWidth, uHeight, colorSpace, usage, request.generateMips);
    stbi_image_free(decoded);
    if (sliceIdx == 0) expectedMipCount = chain.mipCount;

    if (effectiveFormat == TextureTargetFormat::Rgba8) {
      combinedBytes.insert(combinedBytes.end(), chain.bytes.begin(), chain.bytes.end());
    } else if (effectiveFormat == TextureTargetFormat::Bc7) {
      const auto bc7 = encodeBc7MipChain(chain, colorSpace, usage);
      combinedBytes.insert(combinedBytes.end(), bc7.begin(), bc7.end());
    } else {
      const auto astc = encodeAstc4x4MipChain(chain, colorSpace, usage);
      if (astc.isErr()) {
        std::cerr << "atlantis_asset_cooker: ASTC 4x4 encode failed on slice " << sliceIdx << ": " << astc.error()
                  << "\n";
        return 1;
      }
      combinedBytes.insert(combinedBytes.end(), astc.value().begin(), astc.value().end());
    }
  }

  const TextureDataLayout layout = effectiveFormat == TextureTargetFormat::Bc7      ? TextureDataLayout::Bc7
                                   : effectiveFormat == TextureTargetFormat::Astc4x4 ? TextureDataLayout::Astc4x4
                                                                                     : TextureDataLayout::Rgba8;
  const std::int32_t channels = (layout == TextureDataLayout::Rgba8) ? firstChannelsInFile : 4;
  const auto cooked = cookTextureArray(
      combinedBytes.data(), combinedBytes.size(), expectedWidth, expectedHeight,
      static_cast<std::uint32_t>(slicePaths.size()), expectedMipCount, channels, colorSpace, layout, logicalPath, guid,
      artifactPath, metadataPath);
  if (cooked.isErr()) {
    std::cerr << "atlantis_asset_cooker: cook-texture-array failed: " << textureCookErrorMessage(cooked.error())
              << "\n";
    return 1;
  }

  if (writeFragmentAndStamp) {
    if (!writeCookFragment(request, CatalogAssetType::Texture, guid, artifactPath, metadataPath,
                           kArrayTextureArtifactSchemaVersion, std::nullopt, {})) {
      return 1;
    }
    if (!writeStamp(request.stampPath)) {
      std::cerr << "atlantis_asset_cooker: failed to write stamp file: " << request.stampPath << "\n";
      return 1;
    }
  }
  return 0;
}

[[nodiscard]] int runCookTextureArrayMode(const CookCommandRequest& request) {
  std::vector<fs::path> slicePaths;
  slicePaths.reserve(request.arrayInputs.size());
  for (const std::string& p : request.arrayInputs) slicePaths.emplace_back(p);

  const bool directOut = !request.outArtifactPath.empty() && !request.outMetaPath.empty();
  const std::string logicalPath = !request.logicalPath.empty()
                                      ? request.logicalPath
                                      : (!request.sourcePath.empty()
                                             ? computeRelativePathString(request.sourcePath, request.assetRoot)
                                             : fs::path(request.outArtifactPath).filename().generic_string());
  const auto guid = resolveCookGuid(request, CatalogAssetType::Texture);
  if (!guid) return 1;

  const fs::path artifactPath =
      directOut ? fs::path(request.outArtifactPath)
                : fs::path(request.outputDir) / (fs::path(request.stampPath).stem().string() + ".atex");
  const fs::path metadataPath =
      directOut ? fs::path(request.outMetaPath)
                : fs::path(request.outputDir) / (fs::path(request.stampPath).stem().string() + ".atex.meta.txt");

  return cookTextureArrayFromSlicePaths(request, slicePaths, logicalPath, *guid, artifactPath, metadataPath,
                                        !directOut);
}

[[nodiscard]] int runCookTextureMode(const CookCommandRequest& request, bool sealedTexture = false) {
  using atlantis::asset_system::cookTexture;
  using atlantis::asset_system::TextureColorSpace;

  if (fs::path(request.sourcePath).extension() == ".dds") {
    return runCookTextureDdsMode(request);
  }
  if (request.sourcePath.ends_with(".texarray.txt")) {
    if (sealedTexture) {
      std::cerr << "atlantis_asset_cooker: .texarray.txt is not supported for sealed glTF textures\n";
      return 1;
    }
    const auto text = readTextFile(request.sourcePath);
    if (!text) {
      std::cerr << "atlantis_asset_cooker: cannot read texture array list: " << request.sourcePath << "\n";
      return 1;
    }
    const fs::path baseDir = fs::path(request.sourcePath).parent_path();
    std::vector<fs::path> slicePaths;
    std::istringstream iss(*text);
    for (std::string line; std::getline(iss, line);) {
      if (!line.empty() && line.back() == '\r') line.pop_back();
      const auto first = line.find_first_not_of(" \t");
      if (first == std::string::npos || line[first] == '#') continue;
      const auto last = line.find_last_not_of(" \t");
      const fs::path raw(line.substr(first, last - first + 1));
      slicePaths.push_back(raw.is_absolute() ? raw : (baseDir / raw));
    }
    const auto guid = resolveCookGuid(request, CatalogAssetType::Texture);
    if (!guid) return 1;
    const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
    const std::string base = fs::path(request.stampPath).stem().string();
    const fs::path artifactPath = fs::path(request.outputDir) / (base + ".atex");
    const fs::path metadataPath = fs::path(request.outputDir) / (base + ".atex.meta.txt");
    return cookTextureArrayFromSlicePaths(request, slicePaths, relativePath, *guid, artifactPath, metadataPath, true);
  }
  if (fs::path(request.sourcePath).extension() == ".cube") {
    constexpr std::streamoff kMaxCubeBytes = 8 * 1024 * 1024;
    std::ifstream file(request.sourcePath, std::ios::binary | std::ios::ate);
    const auto bytes = file.tellg();
    if (sealedTexture || request.colorSpace != "unorm" || bytes <= 0 || bytes > kMaxCubeBytes) {
      std::cerr << "atlantis_asset_cooker: .cube requires a valid standalone linear texture source\n";
      return 1;
    }
    std::string source(static_cast<std::size_t>(bytes), '\0');
    file.seekg(0);
    if (!file.read(source.data(), static_cast<std::streamsize>(source.size()))) return 1;
    const auto guid = resolveCookGuid(request, CatalogAssetType::Texture);
    if (!guid) return 1;
    const auto base = fs::path(request.stampPath).stem().string();
    const auto artifact = fs::path(request.outputDir) / (base + ".atex");
    const auto metadata = fs::path(request.outputDir) / (base + ".atex.meta.txt");
    const auto cooked = atlantis::asset_system::cookLookLut(
        source, computeRelativePathString(request.sourcePath, request.assetRoot), *guid, artifact, metadata);
    if (cooked.isErr()) {
      std::cerr << "atlantis_asset_cooker: " << textureCookErrorMessage(cooked.error()) << "\n";
      return 1;
    }
    return writeCookFragment(request, CatalogAssetType::Texture, *guid, artifact, metadata,
                             kLookLutTextureArtifactSchemaVersion, std::nullopt, {}) &&
           writeStamp(request.stampPath) ? 0 : 1;
  }

  const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);

  TextureColorSpace colorSpace = TextureColorSpace::Unorm;
  if (request.colorSpace == "srgb") {
    colorSpace = TextureColorSpace::Srgb;
  } else if (request.colorSpace == "unorm") {
    colorSpace = TextureColorSpace::Unorm;
  } else {
    std::cerr << "atlantis_asset_cooker: unrecognized --color-space value: " << request.colorSpace << "\n";
    return 1;
  }

  // The one and only stbi_load() call site in this entire codebase's
  // own runtime-adjacent code (this file's own top comment). Requests 4
  // channels unconditionally -- channelsInFile reports the source's own
  // real decoded channel count for metadata provenance only (Spec 0016
  // Human Review item 9); a non-RGBA source is never rejected here,
  // deliberately unlike png_codec.cpp's own golden-validation
  // ChannelCountMismatch/UnsupportedBitDepth checks.
  int width = 0;
  int height = 0;
  int channelsInFile = 0;
  const bool managed = request.guid.empty() && request.catalogId.starts_with("content:texture_");
  unsigned char* decoded = nullptr;
  if (managed || sealedTexture) {
    constexpr auto limit = textured_gltf::kPngBytes;
    std::ifstream file(request.sourcePath, std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (size > 0 && size <= limit) {
      std::vector<unsigned char> input(static_cast<std::size_t>(size));
      file.seekg(0);
      if (file.read(reinterpret_cast<char*>(input.data()), static_cast<std::streamsize>(input.size())) &&
          file.peek() == std::char_traits<char>::eof()) {
        const auto expected = textured_gltf::managedPng(input);
        if (expected) {
          decoded = stbi_load_from_memory(input.data(), static_cast<int>(input.size()), &width, &height, &channelsInFile, 4);
          if (width != expected->width || height != expected->height || channelsInFile != expected->channels) {
            stbi_image_free(decoded);
            decoded = nullptr;
          }
        }
      }
    }
  } else {
    decoded = stbi_load(request.sourcePath.c_str(), &width, &height, &channelsInFile, 4);
  }
  if (decoded == nullptr) {
    std::cerr << "atlantis_asset_cooker: failed to decode PNG source: " << request.sourcePath << "\n";
    return 1;
  }

  const std::string base = fs::path(request.stampPath).stem().string();
  const fs::path artifactPath = fs::path(request.outputDir) / (base + ".atex");
  const fs::path metadataPath = fs::path(request.outputDir) / (base + ".atex.meta.txt");

  const auto guid = resolveCookGuid(request, atlantis::asset_system::CatalogAssetType::Texture);
  if (!guid) {
    stbi_image_free(decoded);
    return 1;
  }

  const auto targetFormatRes = resolveTextureTargetFormat(request.textureFormat, request.targetPlatform);
  if (targetFormatRes.isErr()) {
    stbi_image_free(decoded);
    std::cerr << "atlantis_asset_cooker: " << targetFormatRes.error() << "\n";
    return 1;
  }
  TextureTargetFormat effectiveFormat = targetFormatRes.value();

  TextureUsage usage = (colorSpace == TextureColorSpace::Srgb) ? TextureUsage::Color : TextureUsage::Data;
  if (!request.textureUsage.empty()) {
    if (request.textureUsage == "color") {
      usage = TextureUsage::Color;
    } else if (request.textureUsage == "normal") {
      usage = TextureUsage::Normal;
    } else if (request.textureUsage == "data") {
      usage = TextureUsage::Data;
    } else {
      stbi_image_free(decoded);
      std::cerr << "atlantis_asset_cooker: unrecognized --texture-usage value: " << request.textureUsage << "\n";
      return 1;
    }
  }

  // Managed Editor textures and default standalone cooks (rgba8, mips=off) retain the exact legacy path.
  const bool useLegacySingleMipRgba8 =
      managed || sealedTexture || (!request.generateMips && effectiveFormat == TextureTargetFormat::Rgba8);

  atlantis::Result<std::monostate, TextureCookError> result =
      atlantis::Result<std::monostate, TextureCookError>::Ok(std::monostate{});
  std::uint32_t artifactSchema = kTextureArtifactSchemaVersion;

  if (useLegacySingleMipRgba8) {
    result = cookTexture(decoded, static_cast<std::uint32_t>(width), static_cast<std::uint32_t>(height),
                         channelsInFile, colorSpace, relativePath, *guid, artifactPath, metadataPath);
    stbi_image_free(decoded);
  } else {
    const std::uint32_t uWidth = static_cast<std::uint32_t>(width);
    const std::uint32_t uHeight = static_cast<std::uint32_t>(height);
    if (effectiveFormat != TextureTargetFormat::Rgba8 &&
        (uWidth < 4U || uHeight < 4U || (uWidth % 4U) != 0U || (uHeight % 4U) != 0U)) {
      if (request.strictCompression) {
        stbi_image_free(decoded);
        std::cerr << "atlantis_asset_cooker: cook failed: "
                  << textureCookErrorMessage(TextureCookError::NonAlignedDimensions) << " (" << uWidth << "x"
                  << uHeight << "): " << request.sourcePath << "\n";
        return 1;
      }
      std::cerr << "atlantis_asset_cooker: warning: non-4-aligned dimensions (" << uWidth << "x" << uHeight
                << ") for " << request.sourcePath << "; falling back to rgba8\n";
      effectiveFormat = TextureTargetFormat::Rgba8;
    }

    const MipChainRgba8 chain =
        generateMipChainRgba8(decoded, uWidth, uHeight, colorSpace, usage, request.generateMips);
    stbi_image_free(decoded);

    if (effectiveFormat == TextureTargetFormat::Rgba8) {
      result = cookTextureRgba8WithMips(chain.bytes.data(), chain.bytes.size(), chain.width, chain.height,
                                        chain.mipCount, channelsInFile, colorSpace, relativePath, *guid, artifactPath,
                                        metadataPath);
    } else if (effectiveFormat == TextureTargetFormat::Bc7) {
      const auto bc7Bytes = encodeBc7MipChain(chain, colorSpace, usage);
      result = cookTextureBc7(bc7Bytes.data(), bc7Bytes.size(), chain.width, chain.height, chain.mipCount, colorSpace,
                              relativePath, *guid, artifactPath, metadataPath);
    } else {
      const auto astcBytes = encodeAstc4x4MipChain(chain, colorSpace, usage);
      if (astcBytes.isErr()) {
        std::cerr << "atlantis_asset_cooker: ASTC 4x4 encode failed: " << astcBytes.error() << "\n";
        return 1;
      }
      result = cookTextureAstc4x4(astcBytes.value().data(), astcBytes.value().size(), chain.width, chain.height,
                                  chain.mipCount, colorSpace, relativePath, *guid, artifactPath, metadataPath);
      artifactSchema = kAstc4x4TextureArtifactSchemaVersion;
    }
  }

  if (result.isErr()) {
    std::cerr << "atlantis_asset_cooker: cook failed: " << textureCookErrorMessage(result.error()) << "\n";
    return 1;
  }
  if (!writeCookFragment(request, CatalogAssetType::Texture, *guid, artifactPath, metadataPath, artifactSchema,
                         std::nullopt, {})) {
    return 1;
  }

  // The managed build writes provenance before completing the stamp.
  if (!managed && !writeStamp(request.stampPath)) {
    std::cerr << "atlantis_asset_cooker: failed to write stamp file: " << request.stampPath << "\n";
    return 1;
  }

  return 0;
}

// Plan 0018 Section P4: mirrors runCookMeshMode()'s own shape exactly
// -- Material, unlike Scene, IS its own asset type with its own AssetId
// (Spec 0018 D1), so it takes a logicalPathInput exactly like
// cookStaticMesh()/cookTexture() do.
[[nodiscard]] const char* materialCookErrorMessage(atlantis::asset_system::MaterialCookError error) {
  switch (error) {
    case atlantis::asset_system::MaterialCookError::SourceFileUnreadable:
      return "source file unreadable";
    case atlantis::asset_system::MaterialCookError::SourceParseFailed:
      return "source parse failed";
    case atlantis::asset_system::MaterialCookError::LogicalPathInvalid:
      return "logical path invalid";
    case atlantis::asset_system::MaterialCookError::AtomicWriteFailed:
      return "atomic write failed";
    case atlantis::asset_system::MaterialCookError::BaseColorFactorOutOfRange:
      return "base_color_factor component out of range (must be finite, in [0, 1])";
    case atlantis::asset_system::MaterialCookError::MaterialFactorOutOfRange:
      return "metallic_factor/roughness_factor/clearcoat_factor/clearcoat_roughness/sheen_color/sheen_roughness "
             "out of range (must be finite, in [0, 1]), or anisotropy_factor out of range (must be finite, in "
             "[-1, 1]), or anisotropy_rotation not finite";
    case atlantis::asset_system::MaterialCookError::EmissiveFactorOutOfRange:
      return "emissive_factor component out of range (must be finite, in [0, 65504])";
  }
  return "unknown material cook error";
}

[[nodiscard]] const char* environmentCookErrorMessage(EnvironmentCookError error) {
  switch (error) {
    case EnvironmentCookError::LogicalPathInvalid:
      return "logical path invalid";
    case EnvironmentCookError::InvalidSourceDimensions:
      return "HDR source must be a non-zero 2:1 equirectangular image";
    case EnvironmentCookError::SourceSizeOverflow:
      return "HDR source size overflow";
    case EnvironmentCookError::NonFiniteSourceValue:
      return "HDR source contains a non-finite RGB value";
    case EnvironmentCookError::NegativeSourceValue:
      return "HDR source contains a negative RGB value";
    case EnvironmentCookError::OutputValueOverflow:
      return "processed environment exceeds binary16 range";
    case EnvironmentCookError::AtomicWriteFailed:
      return "atomic write failed";
  }
  return "unknown environment cook error";
}

[[nodiscard]] int runCookEnvironmentMode(const CookCommandRequest& request) {
  const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
  if (relativePath.size() <= kEnvironmentAuthoringExtension.size() ||
      !relativePath.ends_with(kEnvironmentAuthoringExtension)) {
    std::cerr << "atlantis_asset_cooker: environment source must use the .hdr extension: " << request.sourcePath
              << "\n";
    return 1;
  }
  int width = 0;
  int height = 0;
  int channelsInFile = 0;
  float* decoded = stbi_loadf(request.sourcePath.c_str(), &width, &height, &channelsInFile, 4);
  if (decoded == nullptr) {
    std::cerr << "atlantis_asset_cooker: failed to decode Radiance HDR source: " << request.sourcePath << "\n";
    return 1;
  }

  const std::string base = fs::path(request.stampPath).stem().string();
  const fs::path artifactPath = fs::path(request.outputDir) / (base + ".aenv");
  const fs::path metadataPath = fs::path(request.outputDir) / (base + ".aenv.meta.txt");
  const auto guid = resolveCookGuid(request, atlantis::asset_system::CatalogAssetType::Environment);
  if (!guid) return 1;
  const auto result = cookEnvironment(decoded, static_cast<std::uint32_t>(width), static_cast<std::uint32_t>(height),
                                      relativePath, *guid, artifactPath, metadataPath);
  stbi_image_free(decoded);
  if (result.isErr()) {
    std::cerr << "atlantis_asset_cooker: cook failed: " << environmentCookErrorMessage(result.error()) << "\n";
    return 1;
  }
  if (!writeCookFragment(request, CatalogAssetType::Environment, *guid, artifactPath, metadataPath,
                         kEnvironmentArtifactSchemaVersion, std::nullopt, {})) {
    return 1;
  }
  if (!writeStamp(request.stampPath)) {
    std::cerr << "atlantis_asset_cooker: failed to write stamp file: " << request.stampPath << "\n";
    return 1;
  }
  return 0;
}

[[nodiscard]] int runCookVfxMode(const CookCommandRequest& request) {
  const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
  const std::string base = stripAuthoringExtension(relativePath, kVfxAuthoringExtension);

  const fs::path artifactPath = fs::path(request.outputDir) / (base + ".avfx");
  const fs::path metadataPath = fs::path(request.outputDir) / (base + ".avfx.meta.txt");

  const auto guid = resolveCookGuid(request, atlantis::asset_system::CatalogAssetType::Vfx);
  if (!guid) return 1;
  const auto result = cookVfx(request.sourcePath, relativePath, *guid, artifactPath, metadataPath);
  if (result.isErr()) {
    std::cerr << "atlantis_asset_cooker: cook failed: " << toString(result.error()) << "\n";
    return 1;
  }
  if (!writeCookFragment(request, CatalogAssetType::Vfx, *guid, artifactPath, metadataPath,
                         kVfxArtifactSchemaVersion, kVfxSourceSchemaVersion, {})) {
    return 1;
  }
  if (!writeStamp(request.stampPath)) {
    std::cerr << "atlantis_asset_cooker: failed to write stamp file: " << request.stampPath << "\n";
    return 1;
  }
  return 0;
}

// Only verified preceding steps of this manifest can establish a texture role.
using CookedGltfRoles = std::map<AssetGuid, std::size_t>;
using ManifestTextureColorSpaces = std::map<AssetGuid, TextureColorSpace>;
constexpr std::size_t kWhiteRole = textured_gltf::kRoles.size();

bool validGltfMapRoles(const ParsedMaterialSource& material, const CookedGltfRoles& roles) {
  const auto has = [&roles](const AssetGuid& guid, std::size_t role) {
    const auto entry = roles.find(guid);
    return entry != roles.end() && entry->second == role;
  };
  return material.kind == MaterialKind::PbrDirectLit && material.alphaMode == MaterialAlphaMode::Opaque &&
         material.filter == MaterialSamplerFilter::Linear && material.addressMode == MaterialSamplerAddressMode::Repeat &&
         !material.emissiveTextureAsset && !material.occlusionMapAsset &&
         (has(material.textureAsset, 0) || has(material.textureAsset, kWhiteRole)) &&
         (!material.normalMapAsset || has(*material.normalMapAsset, 1)) &&
         (!material.metallicRoughnessMapAsset || has(*material.metallicRoughnessMapAsset, 2));
}

bool validManifestDataMaps(const ParsedMaterialSource& material, const ManifestTextureColorSpaces& textures) {
  const auto isUnorm = [&textures](const AssetGuid& guid) {
    const auto entry = textures.find(guid);
    return entry != textures.end() && entry->second == TextureColorSpace::Unorm;
  };
  return (!material.metallicRoughnessMapAsset || isUnorm(*material.metallicRoughnessMapAsset)) &&
         (!material.occlusionMapAsset || isUnorm(*material.occlusionMapAsset)) &&
         (material.kind != MaterialKind::PbrTerrainSplat ||
          (isUnorm(material.textureAsset) &&
           (!material.layerNormalAtlasAsset || isUnorm(*material.layerNormalAtlasAsset)) &&
           (!material.layerArmAtlasAsset || isUnorm(*material.layerArmAtlasAsset)))) &&
         (material.kind != MaterialKind::PbrTerrainSplatArray ||
          (isUnorm(material.textureAsset) &&
           (!material.splatWeightMap1Asset || isUnorm(*material.splatWeightMap1Asset)) &&
           (!material.layerNormalArrayAsset || isUnorm(*material.layerNormalArrayAsset)) &&
           (!material.layerArmArrayAsset || isUnorm(*material.layerArmArrayAsset))));
}

[[nodiscard]] int runCookMaterialMode(const CookCommandRequest& request, const CookedGltfRoles* roles = nullptr,
                                      const ManifestTextureColorSpaces* manifestTextures = nullptr) {
  const std::string relativePath = computeRelativePathString(request.sourcePath, request.assetRoot);
  const std::string base = stripAuthoringExtension(relativePath, kMaterialAuthoringExtension);

  const fs::path artifactPath = fs::path(request.outputDir) / (base + ".amaterial");
  const fs::path metadataPath = fs::path(request.outputDir) / (base + ".amaterial.meta.txt");

  const auto guid = resolveCookGuid(request, atlantis::asset_system::CatalogAssetType::Material);
  if (!guid) return 1;
  const auto material = readMaterialSource(request.sourcePath);
  const bool validRoles = material && (roles ? validGltfMapRoles(*material, *roles)
                                             : manifestTextures ? validManifestDataMaps(*material, *manifestTextures)
                                                                : validManagedMapRoles(request, *material));
  if (!validRoles) {
    std::cerr << "atlantis_asset_cooker: invalid material source or managed texture role\n";
    return 1;
  }
  const auto result =
      cookMaterial(request.sourcePath, relativePath, *guid, artifactPath.string(), metadataPath.string());
  if (result.isErr()) {
    std::cerr << "atlantis_asset_cooker: cook failed: " << materialCookErrorMessage(result.error()) << "\n";
    return 1;
  }
  std::vector<AssetGuid> dependencies;
  const auto addDependency = [&dependencies](const AssetGuid& dep) {
    if (std::ranges::find(dependencies, dep) == dependencies.end()) dependencies.push_back(dep);
  };
  addDependency(material->textureAsset);
  if (material->normalMapAsset) addDependency(*material->normalMapAsset);
  if (material->emissiveTextureAsset) addDependency(*material->emissiveTextureAsset);
  if (material->macroTintMapAsset) addDependency(*material->macroTintMapAsset);
  if (material->layerAlbedoHeightAtlasAsset) addDependency(*material->layerAlbedoHeightAtlasAsset);
  if (material->layerNormalAtlasAsset) addDependency(*material->layerNormalAtlasAsset);
  if (material->layerArmAtlasAsset) addDependency(*material->layerArmAtlasAsset);
  if (material->splatWeightMap1Asset) addDependency(*material->splatWeightMap1Asset);
  if (material->layerAlbedoHeightArrayAsset) addDependency(*material->layerAlbedoHeightArrayAsset);
  if (material->layerNormalArrayAsset) addDependency(*material->layerNormalArrayAsset);
  if (material->layerArmArrayAsset) addDependency(*material->layerArmArrayAsset);
  const bool terrainSplat = material->kind == MaterialKind::PbrTerrainSplat;
  const bool terrainSplatArray = material->kind == MaterialKind::PbrTerrainSplatArray;
  const bool anyTerrain = terrainSplat || terrainSplatArray;
  const bool mapped = material->metallicRoughnessMapAsset.has_value();
  if (mapped) addDependency(*material->metallicRoughnessMapAsset);
  const bool occluded = material->occlusionMapAsset.has_value();
  if (occluded) addDependency(*material->occlusionMapAsset);
  const bool mappedMirror = !anyTerrain && material->mirrorBackfaceNormal && (mapped || occluded);
  const bool combined = !anyTerrain && !mappedMirror && occluded && (mapped || material->normalMapAsset);
  const std::uint32_t artifactSchema = terrainSplatArray ? kTerrainSplatArrayMaterialArtifactSchemaVersion
      : terrainSplat ? kTerrainSplatMaterialArtifactSchemaVersion
      : mappedMirror ? kMappedMirrorMaterialArtifactSchemaVersion
      : material->mirrorBackfaceNormal ? kMirrorMaterialArtifactSchemaVersion
      : combined ? kCombinedMaterialArtifactSchemaVersion
      : occluded ? kOcclusionMaterialArtifactSchemaVersion
      : mapped ? kMappedMaterialArtifactSchemaVersion
      : kMaterialArtifactSchemaVersion;
  const std::uint32_t sourceSchema = terrainSplatArray ? kTerrainSplatArrayMaterialSourceSchemaVersion
      : terrainSplat ? kTerrainSplatMaterialSourceSchemaVersion
      : mappedMirror ? kMappedMirrorMaterialSourceSchemaVersion
      : material->mirrorBackfaceNormal ? kMirrorMaterialSourceSchemaVersion
      : combined ? kCombinedMaterialSourceSchemaVersion
      : occluded ? kOcclusionMaterialSourceSchema
      : mapped ? kMappedMaterialSourceSchema
      : kMaterialSourceSchema;
  if (!writeCookFragment(request, CatalogAssetType::Material, *guid, artifactPath, metadataPath, artifactSchema,
                         sourceSchema, std::move(dependencies))) {
    return 1;
  }

  if (!writeStamp(request.stampPath)) {
    std::cerr << "atlantis_asset_cooker: failed to write stamp file: " << request.stampPath << "\n";
    return 1;
  }

  return 0;
}

// Plan 0046 Milestone 2 (ADR-0094 Decision 2, Plan 0046 P8): the
// cook-manifest mode. Runs every line of the import's cook_manifest.txt
// through the same per-kind modes a command line would (in-process, no
// std::system), then merges the import's catalog fragments into
// <import dir>/import.catalog.txt (Plan 0047 P12). Any failing line fails
// the whole mode.
[[nodiscard]] std::string substitutePlaceholders(std::string token, const CookCommandRequest& request) {
  const std::pair<std::string_view, const std::string*> placeholders[] = {
      {"{content_parent}", &request.contentParent},
      {"{import_dir}", &request.importDir},
      {"{cooked_dir}", &request.cookedDir},
  };
  for (const auto& [placeholder, value] : placeholders) {
    for (std::size_t at = token.find(placeholder); at != std::string::npos; at = token.find(placeholder, at)) {
      token.replace(at, placeholder.size(), *value);
      at += value->size();
    }
  }
  return token;
}

[[nodiscard]] int runCookManifestMode(const CookCommandRequest& request) {
  const fs::path importDir(request.importDir);
  const fs::path cookedDir(request.cookedDir);

  std::optional<textured_gltf::Seal> seal;
  CookedGltfRoles roles;
  ManifestTextureColorSpaces manifestTextures;
  std::set<std::string> cookedUris;
  if (!request.managedGltfSealPath.empty()) {
    std::ifstream file(request.managedGltfSealPath, std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    if (size <= 0 || size > 8192) return 1;
    std::string text(static_cast<std::size_t>(size), '\0');
    file.seekg(0);
    if (!file.read(text.data(), size) || file.peek() != std::char_traits<char>::eof()) return 1;
    seal = textured_gltf::parseSeal(text);
    if (!seal || fs::path(request.managedGltfSealPath).lexically_normal() !=
                     (fs::path(request.contentParent) / fs::path(seal->sourcePath).parent_path() /
                      "catalog-source.txt").lexically_normal()) {
      std::cerr << "atlantis_asset_cooker: invalid textured glTF seal\n";
      return 1;
    }
  }

  std::ifstream manifestFile(importDir / "cook_manifest.txt");
  if (!manifestFile.is_open()) {
    std::cerr << "atlantis_asset_cooker: cannot open cook manifest: " << (importDir / "cook_manifest.txt").string()
              << "\n";
    return 1;
  }
  std::vector<fs::path> fragmentPaths;
  std::string line;
  std::size_t lineNumber = 0;
  std::size_t cooked = 0;
  while (std::getline(manifestFile, line)) {
    ++lineNumber;
    if (!line.empty() && line.back() == '\r') line.pop_back();
    if (line.empty() || line[0] == '#') continue;
    // Split before substituting, so a substituted path may hold spaces.
    std::vector<std::string> args;
    std::istringstream tokens(line);
    for (std::string token; tokens >> token;) args.push_back(substitutePlaceholders(token, request));
    CookCommandRequest lineRequest;
    if (!parseCookArguments(args, lineRequest, std::cerr, CookArgumentSource::CookManifestLine) ||
        lineRequest.kind == AssetKind::CookManifest || lineRequest.kind == AssetKind::Environment ||
        lineRequest.kind == AssetKind::MintGuid || lineRequest.kind == AssetKind::Lookup ||
        lineRequest.kind == AssetKind::AssembleCatalog) {
      std::cerr << "atlantis_asset_cooker: cook manifest line " << lineNumber << " is not a texture/material/"
                << "scene/mesh cook: " << line << "\n";
      return 1;
    }
    const auto source = parseCatalogSourceId(lineRequest.catalogId);
    const auto key = textured_gltf::textureKey(source->subKey);
    std::size_t role = kWhiteRole;
    if (key && (!seal || lineRequest.kind != AssetKind::Texture)) return 1;
    if (seal) {
      if (source->root != CatalogRoot::Content || source->path != seal->sourcePath ||
          lineRequest.guid != toString(deriveAssetGuid(seal->root, source->subKey))) return 1;
      if (lineRequest.kind == AssetKind::Texture) {
        if (key) {
          const auto member = std::ranges::find(seal->files, key->uri, &textured_gltf::FileSeal::path);
          const auto path = fs::path(request.contentParent) / fs::path(seal->sourcePath).parent_path() / key->uri;
          std::error_code ec;
          if (member == seal->files.end() || path.lexically_normal() != fs::path(lineRequest.sourcePath).lexically_normal() ||
              lineRequest.colorSpace != (key->role == 0 ? "srgb" : "unorm") ||
              fs::file_size(path, ec) != member->bytes || ec || !cookedUris.insert(std::string(key->uri)).second) return 1;
          role = key->role;
        } else {
          const auto expected = importDir / fs::path(seal->sourcePath).parent_path() / "_importer/white_4x4_bc7.dds";
          if (source->subKey != "fallback/white" || lineRequest.colorSpace != "srgb" ||
              expected.lexically_normal() != fs::path(lineRequest.sourcePath).lexically_normal()) return 1;
        }
      }
    }
    if (!seal && lineRequest.kind == AssetKind::Texture) {
      if (lineRequest.textureFormat.empty()) lineRequest.textureFormat = request.textureFormat;
      if (lineRequest.targetPlatform.empty()) lineRequest.targetPlatform = request.targetPlatform;
      if (!lineRequest.generateMips) lineRequest.generateMips = request.generateMips;
      if (!lineRequest.strictCompression) lineRequest.strictCompression = request.strictCompression;
    }
    const int result = lineRequest.kind == AssetKind::Material
        ? (seal ? runCookMaterialMode(lineRequest, &roles) : runCookMaterialMode(lineRequest, nullptr, &manifestTextures))
        : key ? runCookTextureMode(lineRequest, true) : runCookCommand(lineRequest);
    if (result != 0) {
      std::cerr << "atlantis_asset_cooker: cook manifest line " << lineNumber << " failed: " << line << "\n";
      return 1;
    }
    ++cooked;
    const fs::path artifact = cookArtifactPath(lineRequest);
    const fs::path fragment = artifact.string() + ".catalog.txt";
    fragmentPaths.push_back(fragment);
    if (!seal && lineRequest.kind == AssetKind::Texture) {
      const auto parsedGuid = parseAssetGuid(lineRequest.guid);
      const auto metaText = readTextFile(artifact.string() + ".meta.txt");
      if (parsedGuid.isOk() && metaText) {
        const auto parsedMeta = parseTextureMetadata(*metaText);
        if (parsedMeta.isOk()) manifestTextures.emplace(parsedGuid.value(), parsedMeta.value().format);
      }
    }
    if (seal && lineRequest.kind == AssetKind::Texture) {
      const auto text = readTextFile(fragment);
      if (!text) return 1;
      const auto records = parseAssetCatalogRecords(*text);
      if (records.isErr() || records.value().size() != 1) return 1;
      const auto& record = records.value().front();
      if (record.type != CatalogAssetType::Texture || !record.dependencies.empty() ||
          toString(record.guid) != lineRequest.guid || toString(record.source) != lineRequest.catalogId) return 1;
      std::ifstream file(artifact, std::ios::binary | std::ios::ate);
      const auto size = file.tellg();
      if (size < static_cast<std::streamoff>(kTextureArtifactHeaderSizeBytes) ||
          size > static_cast<std::streamoff>(2048u * 2048u * 4u + kTextureArtifactHeaderSizeBytes)) return 1;
      std::vector<std::byte> bytes(static_cast<std::size_t>(size));
      file.seekg(0);
      if (!file.read(reinterpret_cast<char*>(bytes.data()), size)) return 1;
      const auto decoded = decodeTextureArtifact(bytes);
      if (decoded.isErr() || decoded.value().mipCount != 1 ||
          decoded.value().layout != (key ? TextureDataLayout::Rgba8 : TextureDataLayout::Bc7) ||
          decoded.value().colorSpace != (role == 0 || role == kWhiteRole ? TextureColorSpace::Srgb : TextureColorSpace::Unorm) ||
          !roles.emplace(record.guid, role).second) return 1;
    }
  }
  if (seal && cookedUris.size() != static_cast<std::size_t>(std::ranges::count_if(seal->files,
      [](const auto& file) { return textured_gltf::imagePath(file.path); }))) return 1;

  // Meshes are written by the importer itself, never cooked: each carries
  // its own catalog fragment.
  std::error_code ec;
  std::vector<fs::path> meshFragmentPaths;
  for (const auto& file : fs::directory_iterator(importDir, ec)) {
    if (file.path().filename().string().ends_with(".amesh.catalog.txt")) meshFragmentPaths.push_back(file.path());
  }
  if (ec) {
    std::cerr << "atlantis_asset_cooker: cannot list import directory: " << importDir.string() << "\n";
    return 1;
  }

  // Plan 0047 P12: every record of this import -- each cook's fragment and
  // the importer's mesh fragments, their {import_dir} resolved -- merged
  // into <import dir>/import.catalog.txt, the import's one assembly input.
  const std::string importDirLocation = absoluteLocation(importDir);
  std::vector<AssetCatalogRecord> importRecords;
  const auto addFragment = [&importRecords, &importDirLocation](const fs::path& path, bool resolveImportDir) {
    auto text = readTextFile(path);
    if (!text) {
      std::cerr << "atlantis_asset_cooker: cannot read catalog fragment: " << path.string() << "\n";
      return false;
    }
    if (resolveImportDir) {
      constexpr std::string_view kPlaceholder = "{import_dir}";
      for (std::size_t at = text->find(kPlaceholder); at != std::string::npos; at = text->find(kPlaceholder, at)) {
        text->replace(at, kPlaceholder.size(), importDirLocation);
        at += importDirLocation.size();
      }
    }
    auto records = parseAssetCatalogRecords(*text);
    if (records.isErr()) {
      std::cerr << "atlantis_asset_cooker: malformed catalog fragment: " << path.string() << "\n";
      return false;
    }
    for (AssetCatalogRecord& record : records.value()) importRecords.push_back(std::move(record));
    return true;
  };
  for (const fs::path& path : fragmentPaths) {
    if (!addFragment(path, false)) return 1;
  }
  for (const fs::path& path : meshFragmentPaths) {
    if (!addFragment(path, true)) return 1;
  }
  const std::size_t importRecordCount = importRecords.size();
  const fs::path importCatalogPath = importDir / "import.catalog.txt";
  if (!writeFileReplacing(importCatalogPath, serializeAssetCatalog(std::move(importRecords)))) {
    std::cerr << "atlantis_asset_cooker: failed to write import catalog fragment: " << importCatalogPath.string()
              << "\n";
    return 1;
  }

  std::cout << "atlantis_asset_cooker: cook manifest: " << cooked << " cooks, " << importRecordCount
            << " catalog records -> " << importCatalogPath.generic_string() << "\n";
  if (!writeStamp(request.stampPath)) {
    std::cerr << "atlantis_asset_cooker: failed to write stamp file: " << request.stampPath << "\n";
    return 1;
  }
  return 0;
}

// Plan 0047 P4: one canonical-text GUID per line on stdout.
[[nodiscard]] int runMintGuidMode(const CookCommandRequest& request) {
  for (const atlantis::asset_system::AssetGuid& guid : mintAssetGuids(request.mintCount)) {
    std::cout << atlantis::asset_system::toString(guid) << "\n";
  }
  return 0;
}

[[nodiscard]] const char* catalogSourceParseErrorMessage(atlantis::asset_system::CatalogSourceParseError error) {
  using atlantis::asset_system::CatalogSourceParseError;
  switch (error) {
    case CatalogSourceParseError::UnknownVersion:
      return "unknown catalog source version";
    case CatalogSourceParseError::EntryCountMismatch:
      return "entry_count does not match the entries";
    case CatalogSourceParseError::MalformedEntry:
      return "malformed entry";
    case CatalogSourceParseError::NilGuid:
      return "nil GUID";
    case CatalogSourceParseError::UnknownType:
      return "unknown asset type";
    case CatalogSourceParseError::UnknownRoot:
      return "unknown root";
    case CatalogSourceParseError::NonNormalPath:
      return "path is not in normalized logical-path form";
    case CatalogSourceParseError::Unsorted:
      return "entries are not in (root, path) order";
    case CatalogSourceParseError::DuplicateGuid:
      return "duplicate GUID";
    case CatalogSourceParseError::DuplicatePath:
      return "duplicate (root, path)";
  }
  return "unknown error";
}

// Plan 0047 M2: prints the matching catalog-source entry line, the
// readability aid Spec 0047 Q4 relies on.
// Plan 0047 M4: the matching record of a cooked catalog, by --guid= or by
// its full source (<root>:<path>[#<sub-key>]).
[[nodiscard]] int runLookupCatalogMode(const CookCommandRequest& request) {
  const auto text = readTextFile(request.catalogPath);
  if (!text) {
    std::cerr << "atlantis_asset_cooker: cannot open catalog: " << request.catalogPath << "\n";
    return 1;
  }
  const auto records = parseAssetCatalogRecords(*text);
  if (records.isErr()) {
    std::cerr << "atlantis_asset_cooker: invalid catalog: " << request.catalogPath << "\n";
    return 1;
  }
  std::optional<AssetGuid> guid;
  if (!request.guid.empty()) {
    const auto parsed = parseAssetGuid(request.guid);
    if (parsed.isErr()) {
      std::cerr << "atlantis_asset_cooker: --guid is not a canonical GUID: " << request.guid << "\n";
      return 1;
    }
    guid = parsed.value();
  }
  for (const AssetCatalogRecord& record : records.value()) {
    if (guid ? record.guid == *guid : toString(record.source) == request.sourcePath) {
      std::cout << formatAssetCatalogRecord(record) << "\n";
      return 0;
    }
  }
  std::cerr << "atlantis_asset_cooker: no catalog record for "
            << (request.guid.empty() ? request.sourcePath : request.guid) << "\n";
  return 1;
}

[[nodiscard]] int runLookupMode(const CookCommandRequest& request) {
  using atlantis::asset_system::CatalogRoot;
  using atlantis::asset_system::CatalogSourceEntry;

  if (!request.catalogPath.empty()) return runLookupCatalogMode(request);

  std::ifstream file(request.catalogSourcePath, std::ios::binary);
  if (!file.is_open()) {
    std::cerr << "atlantis_asset_cooker: cannot open catalog source: " << request.catalogSourcePath << "\n";
    return 1;
  }
  const std::string text((std::istreambuf_iterator<char>(file)), std::istreambuf_iterator<char>());
  const auto catalog = atlantis::asset_system::parseAssetCatalogSource(text);
  if (catalog.isErr()) {
    std::cerr << "atlantis_asset_cooker: invalid catalog source " << request.catalogSourcePath << ": "
              << catalogSourceParseErrorMessage(catalog.error()) << "\n";
    return 1;
  }

  const CatalogSourceEntry* found = nullptr;
  if (!request.guid.empty()) {
    const auto guid = atlantis::asset_system::parseAssetGuid(request.guid);
    if (guid.isErr()) {
      std::cerr << "atlantis_asset_cooker: --guid is not a canonical GUID: " << request.guid << "\n";
      return 1;
    }
    found = catalog.value().find(guid.value());
  } else {
    const std::size_t colon = request.sourcePath.find(':');
    const auto root = colon == std::string::npos
                          ? std::nullopt
                          : atlantis::asset_system::parseCatalogRoot(std::string_view(request.sourcePath).substr(0, colon));
    if (!root) {
      std::cerr << "atlantis_asset_cooker: --source must be <assets|content>:<path>: " << request.sourcePath << "\n";
      return 1;
    }
    found = catalog.value().find(*root, std::string_view(request.sourcePath).substr(colon + 1));
  }
  if (found == nullptr) {
    std::cerr << "atlantis_asset_cooker: no catalog source entry for "
              << (request.guid.empty() ? request.sourcePath : request.guid) << "\n";
    return 1;
  }
  std::cout << atlantis::asset_system::formatCatalogSourceEntry(*found) << "\n";
  return 0;
}

// Plan 0047 P13 (ADR-0098 D2): reads the catalog source, the declarations
// and the fragment list (one path per line), assembles, and writes the
// catalog and each closure only when the whole set passes.
[[nodiscard]] int runAssembleCatalogMode(const CookCommandRequest& request) {
  const auto sourceText = readTextFile(request.catalogSourcePath);
  if (!sourceText) {
    std::cerr << "atlantis_asset_cooker: cannot open catalog source: " << request.catalogSourcePath << "\n";
    return 1;
  }
  const auto catalogSource = parseAssetCatalogSource(*sourceText);
  if (catalogSource.isErr()) {
    std::cerr << "atlantis_asset_cooker: invalid catalog source " << request.catalogSourcePath << ": "
              << catalogSourceParseErrorMessage(catalogSource.error()) << "\n";
    return 1;
  }
  const auto declarationsText = readTextFile(request.declarationsPath);
  const auto declarations = declarationsText ? parseAssetDeclarations(*declarationsText) : std::nullopt;
  if (!declarations) {
    std::cerr << "atlantis_asset_cooker: cannot read declarations: " << request.declarationsPath << "\n";
    return 1;
  }
  const auto fragmentListText = readTextFile(request.fragmentListPath);
  if (!fragmentListText) {
    std::cerr << "atlantis_asset_cooker: cannot read fragment list: " << request.fragmentListPath << "\n";
    return 1;
  }

  AssetCatalogAssemblyRequest assembly;
  assembly.catalogSource = &catalogSource.value();
  assembly.declarations = *declarations;
  std::istringstream fragmentLines(*fragmentListText);
  for (std::string line; std::getline(fragmentLines, line);) {
    if (!line.empty() && line.back() == '\r') line.pop_back();
    if (!line.empty()) assembly.fragmentPaths.push_back(line);
  }
  assembly.outPath = request.outPath;
  for (const auto& [sceneText, outPath] : request.closures) {
    const auto scene = parseAssetGuid(sceneText);
    if (scene.isErr()) {
      std::cerr << "atlantis_asset_cooker: --closure scene is not a canonical GUID: " << sceneText << "\n";
      return 1;
    }
    assembly.closures.push_back(AssetCatalogClosureRequest{scene.value(), outPath});
  }

  const auto assembled = assembleAssetCatalog(assembly);
  if (assembled.isErr()) {
    std::cerr << "atlantis_asset_cooker: assemble-catalog: " << toString(assembled.error().error) << ": "
              << assembled.error().subject << "\n";
    return 1;
  }
  if (!writeFileReplacing(request.outPath, assembled.value().catalogText)) {
    std::cerr << "atlantis_asset_cooker: failed to write catalog: " << request.outPath << "\n";
    return 1;
  }
  for (std::size_t i = 0; i < assembly.closures.size(); ++i) {
    if (!writeFileReplacing(assembly.closures[i].outPath, assembled.value().closureTexts[i])) {
      std::cerr << "atlantis_asset_cooker: failed to write closure catalog: " << assembly.closures[i].outPath << "\n";
      return 1;
    }
  }
  std::cout << "atlantis_asset_cooker: assemble-catalog: " << assembled.value().recordCount << " records, "
            << assembled.value().undeclaredSourceEntries
            << " catalog-source entries not declared in this build (content-gated) -> " << request.outPath << "\n";
  return 0;
}

}  // namespace

bool parseCookArguments(const std::vector<std::string>& args, CookCommandRequest& request, std::ostream& err,
                        CookArgumentSource source) {
  bool sawSource = false, sawAssetRoot = false, sawOutputDir = false;
  bool sawUnrecognized = false;
  const auto valueAfterEquals = [](std::string_view arg, std::string_view flag) -> std::optional<std::string> {
    if (arg.substr(0, flag.size()) != flag) return std::nullopt;
    return std::string(arg.substr(flag.size()));
  };

  for (std::size_t argIndex = 0; argIndex < args.size(); ++argIndex) {
    std::string normalizedArg = args[argIndex];
    if (argIndex == 0 && normalizedArg == "cook-texture-array") {
      request.kind = AssetKind::TextureArray;
      continue;
    }
    // Support "--flag value" space-separated form for cook-texture-array subcommand.
    if (request.kind == AssetKind::TextureArray && normalizedArg.starts_with("--") &&
        normalizedArg.find('=') == std::string::npos && normalizedArg != "--strict-compression" &&
        argIndex + 1 < args.size()) {
      normalizedArg += "=";
      normalizedArg += args[++argIndex];
    }
    const std::string_view arg = normalizedArg;
    if (auto sourcePath = valueAfterEquals(arg, "--source=")) {
      request.sourcePath = *sourcePath;
      sawSource = true;
    } else if (auto inputsCsv = valueAfterEquals(arg, "--inputs=")) {
      std::size_t pos = 0;
      while (pos <= inputsCsv->size()) {
        const std::size_t comma = inputsCsv->find(',', pos);
        const std::string token =
            inputsCsv->substr(pos, comma == std::string::npos ? std::string::npos : comma - pos);
        if (!token.empty()) request.arrayInputs.push_back(token);
        if (comma == std::string::npos) break;
        pos = comma + 1;
      }
    } else if (auto logicalPath = valueAfterEquals(arg, "--logical-path=")) {
      request.logicalPath = *logicalPath;
    } else if (auto outArtifact = valueAfterEquals(arg, "--out-artifact=")) {
      request.outArtifactPath = *outArtifact;
    } else if (auto outMeta = valueAfterEquals(arg, "--out-meta=")) {
      request.outMetaPath = *outMeta;
    } else if (auto assetRoot = valueAfterEquals(arg, "--asset-root=")) {
      request.assetRoot = *assetRoot;
      sawAssetRoot = true;
    } else if (auto outputDir = valueAfterEquals(arg, "--output-dir=")) {
      request.outputDir = *outputDir;
      sawOutputDir = true;
    } else if (auto stamp = valueAfterEquals(arg, "--stamp=")) {
      request.stampPath = *stamp;
    } else if (auto importDir = valueAfterEquals(arg, "--import-dir=")) {
      request.importDir = *importDir;
    } else if (auto cookedDir = valueAfterEquals(arg, "--cooked-dir=")) {
      request.cookedDir = *cookedDir;
    } else if (auto contentParent = valueAfterEquals(arg, "--content-parent=")) {
      request.contentParent = *contentParent;
    } else if (auto kind = valueAfterEquals(arg, "--kind=")) {
      if (*kind == "mesh") {
        request.kind = AssetKind::StaticMesh;
      } else if (*kind == "scene") {
        request.kind = AssetKind::Scene;
      } else if (*kind == "texture") {
        request.kind = AssetKind::Texture;
      } else if (*kind == "texture-array") {
        request.kind = AssetKind::TextureArray;
      } else if (*kind == "material") {
        request.kind = AssetKind::Material;
      } else if (*kind == "environment") {
        request.kind = AssetKind::Environment;
      } else if (*kind == "vfx") {
        request.kind = AssetKind::Vfx;
      } else if (*kind == "cook-manifest") {
        request.kind = AssetKind::CookManifest;
      } else if (*kind == "mint-guid") {
        request.kind = AssetKind::MintGuid;
      } else if (*kind == "lookup") {
        request.kind = AssetKind::Lookup;
      } else if (*kind == "assemble-catalog") {
        request.kind = AssetKind::AssembleCatalog;
      } else if (*kind == "cook-physics") {
        request.kind = AssetKind::CookPhysics;
      } else {
        err << "atlantis_asset_cooker: unrecognized --kind value: " << *kind << "\n";
        sawUnrecognized = true;
      }
    } else if (auto colorSpace = valueAfterEquals(arg, "--color-space=")) {
      request.colorSpace = *colorSpace;
    } else if (auto textureFormat = valueAfterEquals(arg, "--texture-format=")) {
      if (*textureFormat != "rgba8" && *textureFormat != "bc7" && *textureFormat != "astc4x4" &&
          *textureFormat != "auto") {
        err << "atlantis_asset_cooker: unrecognized --texture-format value: " << *textureFormat << "\n";
        sawUnrecognized = true;
      } else {
        request.textureFormat = *textureFormat;
      }
    } else if (auto targetPlatform = valueAfterEquals(arg, "--target-platform=")) {
      if (*targetPlatform != "windows" && *targetPlatform != "linux" && *targetPlatform != "android" &&
          *targetPlatform != "macos" && *targetPlatform != "ios") {
        err << "atlantis_asset_cooker: unrecognized --target-platform value: " << *targetPlatform << "\n";
        sawUnrecognized = true;
      } else {
        request.targetPlatform = *targetPlatform;
      }
    } else if (auto genMips = valueAfterEquals(arg, "--generate-mips=")) {
      if (*genMips == "on") {
        request.generateMips = true;
      } else if (*genMips == "off") {
        request.generateMips = false;
      } else {
        err << "atlantis_asset_cooker: --generate-mips must be on or off: " << *genMips << "\n";
        sawUnrecognized = true;
      }
    } else if (auto texUsage = valueAfterEquals(arg, "--texture-usage=")) {
      if (*texUsage != "color" && *texUsage != "normal" && *texUsage != "data") {
        err << "atlantis_asset_cooker: unrecognized --texture-usage value: " << *texUsage << "\n";
        sawUnrecognized = true;
      } else {
        request.textureUsage = *texUsage;
      }
    } else if (arg == "--strict-compression") {
      request.strictCompression = true;
    } else if (auto catalogSource = valueAfterEquals(arg, "--catalog-source=")) {
      request.catalogSourcePath = *catalogSource;
    } else if (auto declarations = valueAfterEquals(arg, "--declarations=")) {
      request.declarationsPath = *declarations;
    } else if (auto guid = valueAfterEquals(arg, "--guid=")) {
      request.guid = *guid;
    } else if (auto catalogId = valueAfterEquals(arg, "--catalog-id=")) {
      request.catalogId = *catalogId;
    } else if (auto seal = valueAfterEquals(arg, "--managed-gltf-seal=")) {
      if (seal->empty() || !request.managedGltfSealPath.empty()) return false;
      request.managedGltfSealPath = *seal;
    } else if (auto catalogPath = valueAfterEquals(arg, "--catalog=")) {
      request.catalogPath = *catalogPath;
    } else if (auto compManifest = valueAfterEquals(arg, "--components-manifest=")) {
      request.componentsManifestPath = *compManifest;
    } else if (auto stageRoot = valueAfterEquals(arg, "--stage-root=")) {
      request.stageRoot = *stageRoot;
    } else if (auto manifestOut = valueAfterEquals(arg, "--manifest-out=")) {
      request.manifestOutPath = *manifestOut;
    } else if (auto projectRoot = valueAfterEquals(arg, "--project-root=")) {
      request.projectRoot = *projectRoot;
    } else if (arg == "--force") {
      request.forceRecook = true;
    } else if (auto fragmentList = valueAfterEquals(arg, "--fragment-list=")) {
      request.fragmentListPath = *fragmentList;
    } else if (auto outPath = valueAfterEquals(arg, "--out=")) {
      request.outPath = *outPath;
    } else if (auto closure = valueAfterEquals(arg, "--closure=")) {
      const std::size_t eq = closure->find('=');
      if (eq == std::string::npos || eq == 0 || eq + 1 == closure->size()) {
        err << "atlantis_asset_cooker: --closure must be <scene guid>=<out>: " << *closure << "\n";
        sawUnrecognized = true;
      } else {
        request.closures.emplace_back(closure->substr(0, eq), closure->substr(eq + 1));
      }
    } else if (auto count = valueAfterEquals(arg, "--count=")) {
      std::uint32_t parsedCount = 0;
      const char* end = count->data() + count->size();
      const auto [ptr, ec] = std::from_chars(count->data(), end, parsedCount);
      if (ec != std::errc{} || ptr != end || parsedCount == 0) {
        err << "atlantis_asset_cooker: --count must be a positive integer: " << *count << "\n";
        sawUnrecognized = true;
      } else {
        request.mintCount = parsedCount;
      }
    } else {
      err << "atlantis_asset_cooker: unrecognized argument: " << arg << "\n";
      sawUnrecognized = true;
    }
  }

  bool haveRequiredFlags = false;
  if (request.kind == AssetKind::MintGuid) {
    haveRequiredFlags = true;
  } else if (request.kind == AssetKind::Lookup) {
    haveRequiredFlags = (request.catalogSourcePath.empty() != request.catalogPath.empty()) &&
                        (request.guid.empty() != !sawSource);
  } else if (request.kind == AssetKind::AssembleCatalog) {
    haveRequiredFlags = !request.catalogSourcePath.empty() && !request.declarationsPath.empty() &&
                        !request.fragmentListPath.empty() && !request.outPath.empty();
  } else if (request.kind == AssetKind::CookPhysics) {
    haveRequiredFlags = !request.catalogPath.empty() && !request.componentsManifestPath.empty() &&
                        !request.stageRoot.empty() && sawOutputDir && !request.manifestOutPath.empty();
  } else if (request.kind == AssetKind::CookManifest) {
    haveRequiredFlags = !request.importDir.empty() && !request.cookedDir.empty() && !request.contentParent.empty();
  } else if (request.kind == AssetKind::TextureArray) {
    const bool directOut = !request.outArtifactPath.empty() && !request.outMetaPath.empty() && !request.guid.empty();
    const bool catalogOut = sawSource && sawAssetRoot && sawOutputDir && !request.stampPath.empty();
    haveRequiredFlags = !request.arrayInputs.empty() && !request.colorSpace.empty() && (directOut || catalogOut);
  } else {
    haveRequiredFlags = sawSource && sawAssetRoot && sawOutputDir;
  }
  // Plan 0047 P7: a per-asset cook takes its GUID from --catalog-source= on
  // the command line and from --guid= on a cook-manifest line, never the
  // other way round, so a build script can never carry a GUID.
  const bool isCookKind = request.kind == AssetKind::StaticMesh || request.kind == AssetKind::Scene ||
                          request.kind == AssetKind::Texture || request.kind == AssetKind::Material ||
                          request.kind == AssetKind::Environment || request.kind == AssetKind::Vfx;
  const bool isDirectTextureArray =
      request.kind == AssetKind::TextureArray && !request.outArtifactPath.empty() && !request.outMetaPath.empty();
  if (!request.guid.empty() && request.kind != AssetKind::Lookup && !isDirectTextureArray &&
      !((isCookKind || request.kind == AssetKind::TextureArray) && source == CookArgumentSource::CookManifestLine)) {
    err << "atlantis_asset_cooker: --guid= is accepted only with --kind=lookup, cook-texture-array direct output, or on a cook-manifest line\n";
    return false;
  }
  if ((isCookKind || (request.kind == AssetKind::TextureArray && !isDirectTextureArray)) &&
      source == CookArgumentSource::CommandLine && request.catalogSourcePath.empty()) {
    err << "atlantis_asset_cooker: a cook needs --catalog-source=<path>\n";
    return false;
  }
  if (isCookKind && source == CookArgumentSource::CookManifestLine &&
      (request.guid.empty() || !request.catalogSourcePath.empty())) {
    err << "atlantis_asset_cooker: a cook-manifest line needs --guid= and no --catalog-source=\n";
    return false;
  }
  // Plan 0047 P12: likewise the imported record's source.
  if (!request.managedGltfSealPath.empty() &&
      (request.kind != AssetKind::CookManifest || source != CookArgumentSource::CommandLine)) return false;
  if (!request.catalogPath.empty() && request.kind != AssetKind::Lookup && request.kind != AssetKind::CookPhysics) {
    err << "atlantis_asset_cooker: --catalog= is accepted only with --kind=lookup or --kind=cook-physics\n";
    return false;
  }
  const auto managedMaterial = request.kind == AssetKind::Material && source == CookArgumentSource::CommandLine
      ? parseCatalogSourceId(request.catalogId) : std::nullopt;
  const bool managedMaterialSource = managedMaterial && managedMaterial->root == CatalogRoot::Content &&
      managedMaterial->subKey.empty() && managedMaterial->path.starts_with("material_") &&
      managedMaterial->path.ends_with("/source.material.txt") &&
      managedMaterial->path == computeRelativePathString(request.sourcePath, request.assetRoot);
  const auto managedTexture = request.kind == AssetKind::Texture && source == CookArgumentSource::CommandLine
      ? parseCatalogSourceId(request.catalogId) : std::nullopt;
  const bool managedTextureSource = managedTexture && managedTexture->root == CatalogRoot::Content &&
      managedTexture->subKey.empty() && managedTexture->path.starts_with("texture_") &&
      ((managedTexture->path.ends_with("/source.png") && request.colorSpace == "srgb") ||
       ((managedTexture->path.ends_with("/normal.png") || isMetallicRoughnessSource(*managedTexture) ||
         isOcclusionSource(*managedTexture)) &&
        request.colorSpace == "unorm")) &&
      managedTexture->path == computeRelativePathString(request.sourcePath, request.assetRoot);
  if (!request.catalogId.empty() && !(isCookKind && source == CookArgumentSource::CookManifestLine) &&
      !managedMaterialSource && !managedTextureSource) {
    err << "atlantis_asset_cooker: --catalog-id= requires a cook-manifest line or a matching managed source\n";
    return false;
  }
  if (isCookKind && source == CookArgumentSource::CookManifestLine &&
      !parseCatalogSourceId(request.catalogId).has_value()) {
    err << "atlantis_asset_cooker: a cook-manifest line needs --catalog-id=<root>:<path>[#<sub-key>]\n";
    return false;
  }
  return !sawUnrecognized && haveRequiredFlags;
}

int runCookCommand(const CookCommandRequest& request) {
  switch (request.kind) {
    case AssetKind::StaticMesh:
      return runCookMeshMode(request);
    case AssetKind::Scene:
      return runCookSceneMode(request);
    case AssetKind::Texture:
      return runCookTextureMode(request);
    case AssetKind::TextureArray:
      return runCookTextureArrayMode(request);
    case AssetKind::Material:
      return runCookMaterialMode(request);
    case AssetKind::Environment:
      return runCookEnvironmentMode(request);
    case AssetKind::Vfx:
      return runCookVfxMode(request);
    case AssetKind::CookManifest:
      return runCookManifestMode(request);
    case AssetKind::MintGuid:
      return runMintGuidMode(request);
    case AssetKind::Lookup:
      return runLookupMode(request);
    case AssetKind::AssembleCatalog:
      return runAssembleCatalogMode(request);
    case AssetKind::CookPhysics:
      return runCookPhysicsMode(request);
  }
  return runCookMeshMode(request);
}

}  // namespace atlantis::tools::asset_cooker
