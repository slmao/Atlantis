#include <atlantis/tools/project_model/project_diagnostics.h>

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_catalog_source.h>
#include <atlantis/asset_system/decode_scene.h>
#include <atlantis/asset_system/material_source.h>
#include <atlantis/asset_system/scene_source.h>

#include <algorithm>
#include <fstream>
#include <locale>
#include <map>
#include <set>
#include <sstream>

namespace atlantis::tools::project_model {

namespace {

namespace fs = std::filesystem;
namespace as = atlantis::asset_system;

[[nodiscard]] std::optional<std::string> readTextFile(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  if (!in) return std::nullopt;
  std::ostringstream ss;
  ss << in.rdbuf();
  return ss.str();
}

[[nodiscard]] std::string jsonEscape(std::string_view text) {
  std::string out;
  out.reserve(text.size() + 8);
  for (char c : text) {
    switch (c) {
      case '"': out += "\\\""; break;
      case '\\': out += "\\\\"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      default:
        if (static_cast<unsigned char>(c) < 0x20) out += ' ';
        else out += c;
        break;
    }
  }
  return out;
}

[[nodiscard]] fs::path resolveCatalogEntryFile(
    const fs::path& projectRoot, const ProjectManifest& manifest, const as::CatalogSourceEntry& entry) {
  if (entry.root == as::CatalogRoot::Content) return projectRoot / "content" / fs::path(entry.path);
  return projectRoot / fs::path(manifest.assetsRoot) / fs::path(entry.path);
}

void writeUsageJson(std::ostringstream& out, const AssetReferenceUsage& u) {
  out << "{\"ownerPath\":\"" << jsonEscape(u.ownerPath) << "\",\"ownerKind\":\"" << jsonEscape(u.ownerKind)
      << "\",\"nodeId\":" << u.nodeId << ",\"nodeGuid\":\"" << jsonEscape(u.nodeGuid)
      << "\",\"field\":\"" << jsonEscape(u.field) << "\",\"targetGuid\":\"" << as::toString(u.targetGuid) << "\"}";
}

}  // namespace

std::string_view toString(BrokenRefReason reason) noexcept {
  switch (reason) {
    case BrokenRefReason::MissingFromCatalog: return "MissingFromCatalog";
    case BrokenRefReason::SourceDeleted: return "SourceDeleted";
    case BrokenRefReason::EntrySceneInvalid: return "EntrySceneInvalid";
    case BrokenRefReason::OwnerParseFailed: return "OwnerParseFailed";
  }
  return "Unknown";
}

atlantis::Result<ProjectReferenceReport, std::string> analyzeProjectReferences(
    const fs::path& projectRoot,
    const ProjectManifest& manifest,
    const std::optional<fs::path>& cookedCatalogPath) {
  using R = atlantis::Result<ProjectReferenceReport, std::string>;

  const fs::path catalogPath = projectRoot / fs::path(manifest.catalogSource);
  const auto catalogText = readTextFile(catalogPath);
  if (!catalogText.has_value()) {
    return R::Err("cannot read catalog source: " + catalogPath.generic_string());
  }
  auto parsedCatalog = as::parseAssetCatalogSource(*catalogText);
  if (parsedCatalog.isErr()) {
    return R::Err("invalid asset_catalog.txt: " + catalogPath.generic_string());
  }

  ProjectReferenceReport report;
  report.projectName = manifest.name;

  std::map<as::AssetGuid, std::size_t> indexByGuid;
  std::map<std::string, std::size_t> gltfIndexByContentPath;
  std::error_code ec;

  for (const as::CatalogSourceEntry& entry : parsedCatalog.value().entries()) {
    const fs::path diskPath = resolveCatalogEntryFile(projectRoot, manifest, entry);
    const bool exists = fs::is_regular_file(diskPath, ec);
    const std::string typeStr(as::toString(entry.type));
    const std::string rootStr(as::toString(entry.root));

    const std::size_t idx = report.catalogAssets.size();
    report.catalogAssets.push_back(CatalogAssetInfo{
        entry.guid, typeStr, rootStr, entry.path, {}, std::nullopt, exists});
    indexByGuid[entry.guid] = idx;
    if (entry.type == as::CatalogAssetType::GltfImport && entry.root == as::CatalogRoot::Content) {
      gltfIndexByContentPath[entry.path] = idx;
    }

    if (!exists) {
      report.missingSources.push_back(MissingSourceEntry{
          entry.guid, typeStr, rootStr, entry.path, diskPath.generic_string()});
    }
  }

  // Incorporate cooked catalog records so glTF-derived child GUIDs resolve and link to their owning gltf_import root.
  const fs::path cookedPath = cookedCatalogPath.value_or(projectRoot / fs::path(manifest.cookedDir) / "asset_catalog.txt");
  if (fs::is_regular_file(cookedPath, ec)) {
    if (const auto cookedText = readTextFile(cookedPath)) {
      auto parsedRecords = as::parseAssetCatalogRecords(*cookedText);
      if (parsedRecords.isOk()) {
        for (const as::AssetCatalogRecord& rec : parsedRecords.value()) {
          if (indexByGuid.contains(rec.guid)) continue;
          std::optional<as::AssetGuid> ownerGltf;
          bool sourceExists = true;
          if (rec.source.root == as::CatalogRoot::Content) {
            const auto it = gltfIndexByContentPath.find(rec.source.path);
            if (it != gltfIndexByContentPath.end()) {
              ownerGltf = report.catalogAssets[it->second].guid;
              sourceExists = report.catalogAssets[it->second].sourceExists;
            } else {
              sourceExists = false;
            }
          }
          const std::size_t idx = report.catalogAssets.size();
          report.catalogAssets.push_back(CatalogAssetInfo{
              rec.guid, std::string(as::toString(rec.type)), std::string(as::toString(rec.source.root)),
              rec.source.path, rec.source.subKey, ownerGltf, sourceExists});
          indexByGuid[rec.guid] = idx;
        }
      }
    }
  }

  const auto checkReference = [&](std::string_view ownerPath, std::string_view ownerKind, std::uint32_t nodeId,
                                  std::string_view nodeGuid, std::string_view field, const as::AssetGuid& target) {
    report.usages.push_back(AssetReferenceUsage{
        std::string(ownerPath), std::string(ownerKind), nodeId, std::string(nodeGuid), std::string(field), target});

    const auto it = indexByGuid.find(target);
    if (it == indexByGuid.end()) {
      report.brokenReferences.push_back(BrokenReferenceEntry{
          std::string(ownerPath), std::string(ownerKind), nodeId, std::string(nodeGuid), std::string(field), target,
          BrokenRefReason::MissingFromCatalog, "referenced asset GUID is not declared in catalog"});
      return;
    }
    const CatalogAssetInfo& info = report.catalogAssets[it->second];
    if (!info.sourceExists) {
      std::string detail = "referenced asset source is missing on disk: " + info.root + ":" + info.logicalPath;
      if (!info.subKey.empty()) detail += "#" + info.subKey;
      report.brokenReferences.push_back(BrokenReferenceEntry{
          std::string(ownerPath), std::string(ownerKind), nodeId, std::string(nodeGuid), std::string(field), target,
          BrokenRefReason::SourceDeleted, std::move(detail)});
    }
  };

  // Validate project entrySceneGuid.
  const auto entryIt = indexByGuid.find(manifest.entrySceneGuid);
  if (entryIt == indexByGuid.end() || report.catalogAssets[entryIt->second].type != "scene") {
    report.brokenReferences.push_back(BrokenReferenceEntry{
        "atlantis.project.json", "project", 0, {}, "entrySceneGuid", manifest.entrySceneGuid,
        BrokenRefReason::EntrySceneInvalid, "entrySceneGuid does not match a declared scene asset"});
  } else if (!report.catalogAssets[entryIt->second].sourceExists) {
    report.brokenReferences.push_back(BrokenReferenceEntry{
        "atlantis.project.json", "project", 0, {}, "entrySceneGuid", manifest.entrySceneGuid,
        BrokenRefReason::SourceDeleted,
        "entry scene source file is missing: " + report.catalogAssets[entryIt->second].logicalPath});
  }

  // Scan every declared scene and material source file present on disk.
  for (const as::CatalogSourceEntry& entry : parsedCatalog.value().entries()) {
    const fs::path diskPath = resolveCatalogEntryFile(projectRoot, manifest, entry);
    if (!fs::is_regular_file(diskPath, ec)) continue;
    const std::string ownerLabel = std::string(as::toString(entry.root)) + "/" + entry.path;

    if (entry.type == as::CatalogAssetType::Scene) {
      const auto text = readTextFile(diskPath);
      if (!text.has_value()) continue;
      auto parsed = as::parseSceneSource(*text);
      if (parsed.isErr()) {
        report.brokenReferences.push_back(BrokenReferenceEntry{
            ownerLabel, "scene", 0, {}, "source", entry.guid, BrokenRefReason::OwnerParseFailed,
            "scene source failed grammar validation"});
        continue;
      }
      if (parsed.value().environment.has_value()) {
        checkReference(ownerLabel, "scene", 0, {}, "environment", *parsed.value().environment);
      }
      for (const as::ParsedSceneNode& node : parsed.value().nodes) {
        const std::string nodeGuid = as::toString(node.entityGuid);
        if (node.meshAsset.has_value()) {
          checkReference(ownerLabel, "scene", node.nodeId, nodeGuid, "mesh", *node.meshAsset);
        }
        if (node.materialAsset.has_value()) {
          checkReference(ownerLabel, "scene", node.nodeId, nodeGuid, "material", *node.materialAsset);
        }
        if (node.camera.has_value() && node.camera->lookLutAsset.has_value()) {
          checkReference(ownerLabel, "scene", node.nodeId, nodeGuid, "camera_lut", *node.camera->lookLutAsset);
        }
      }
    } else if (entry.type == as::CatalogAssetType::Material) {
      const auto text = readTextFile(diskPath);
      if (!text.has_value()) continue;
      auto parsed = as::parseMaterialSource(*text);
      if (parsed.isErr()) {
        report.brokenReferences.push_back(BrokenReferenceEntry{
            ownerLabel, "material", 0, {}, "source", entry.guid, BrokenRefReason::OwnerParseFailed,
            "material source failed grammar validation"});
        continue;
      }
      if (parsed.value().textureAsset != as::AssetGuid{}) {
        checkReference(ownerLabel, "material", 0, {}, "texture", parsed.value().textureAsset);
      }
      if (parsed.value().normalMapAsset.has_value()) {
        checkReference(ownerLabel, "material", 0, {}, "normal_map", *parsed.value().normalMapAsset);
      }
      if (parsed.value().emissiveTextureAsset.has_value()) {
        checkReference(ownerLabel, "material", 0, {}, "emissive_texture", *parsed.value().emissiveTextureAsset);
      }
      if (parsed.value().metallicRoughnessMapAsset.has_value()) {
        checkReference(ownerLabel, "material", 0, {}, "metallic_roughness_map",
                       *parsed.value().metallicRoughnessMapAsset);
      }
      if (parsed.value().occlusionMapAsset.has_value()) {
        checkReference(ownerLabel, "material", 0, {}, "occlusion_map", *parsed.value().occlusionMapAsset);
      }
      if (parsed.value().macroTintMapAsset.has_value()) {
        checkReference(ownerLabel, "material", 0, {}, "macro_tint_map", *parsed.value().macroTintMapAsset);
      }
      if (parsed.value().layerAlbedoHeightAtlasAsset.has_value()) {
        checkReference(ownerLabel, "material", 0, {}, "layer_albedo_height_atlas",
                       *parsed.value().layerAlbedoHeightAtlasAsset);
      }
      if (parsed.value().layerNormalAtlasAsset.has_value()) {
        checkReference(ownerLabel, "material", 0, {}, "layer_normal_atlas", *parsed.value().layerNormalAtlasAsset);
      }
      if (parsed.value().layerArmAtlasAsset.has_value()) {
        checkReference(ownerLabel, "material", 0, {}, "layer_arm_atlas", *parsed.value().layerArmAtlasAsset);
      }
    }
  }

  // Scan gameplay/scenes/*.components.json for P2 3D physics collision asset GUIDs (Spec 0350 R3).
  const fs::path compScenesDir = projectRoot / "gameplay" / "scenes";
  if (fs::is_directory(compScenesDir, ec)) {
    std::vector<fs::path> sidecarFiles;
    for (const auto& entry : fs::directory_iterator(compScenesDir, ec)) {
      if (entry.is_regular_file(ec) && entry.path().filename().generic_string().ends_with(".components.json")) {
        sidecarFiles.push_back(entry.path());
      }
    }
    std::sort(sidecarFiles.begin(), sidecarFiles.end());
    for (const fs::path& compFile : sidecarFiles) {
      const auto text = readTextFile(compFile);
      if (!text.has_value()) continue;
      const std::string ownerLabel = "gameplay/scenes/" + compFile.filename().generic_string();
      const auto scanAssetField = [&](std::string_view keyToken, std::string_view fieldName) {
        std::size_t pos = 0;
        while ((pos = text->find(keyToken, pos)) != std::string::npos) {
          pos += keyToken.size();
          while (pos < text->size() && (text->at(pos) == ' ' || text->at(pos) == '\t' || text->at(pos) == ':')) ++pos;
          if (pos >= text->size() || text->at(pos) != '"') continue;
          const std::size_t qStart = pos + 1;
          const std::size_t qEnd = text->find('"', qStart);
          if (qEnd == std::string::npos) break;
          const std::string_view guidStr(text->data() + qStart, qEnd - qStart);
          pos = qEnd + 1;
          if (guidStr == "00000000-0000-0000-0000-000000000000") continue;
          if (const auto parsedGuid = as::parseAssetGuid(guidStr); parsedGuid.isOk()) {
            checkReference(ownerLabel, "scene_components", 0, {}, fieldName, parsedGuid.value());
          }
        }
      };
      scanAssetField("\"SourceMeshAsset\"", "SourceMeshAsset");
      scanAssetField("\"HeightMapAsset\"", "HeightMapAsset");
    }
  }

  return R::Ok(std::move(report));
}

std::vector<AssetReferenceUsage> queryDeletionImpact(
    const ProjectReferenceReport& report, std::string_view guidOrPath) {
  std::set<as::AssetGuid> targetGuids;
  std::string normalized(guidOrPath);
  std::replace(normalized.begin(), normalized.end(), '\\', '/');

  if (auto parsedGuid = as::parseAssetGuid(normalized); parsedGuid.isOk()) {
    targetGuids.insert(parsedGuid.value());
  }

  // Match logical path with or without root prefix ("assets/" or "content/"), plus owned glTF child GUIDs.
  for (const CatalogAssetInfo& info : report.catalogAssets) {
    const std::string withRoot = info.root + "/" + info.logicalPath;
    const std::string colonKey = info.root + ":" + info.logicalPath;
    const bool pathMatches =
        (normalized == info.logicalPath || normalized == withRoot || normalized == colonKey);
    if (pathMatches) targetGuids.insert(info.guid);
  }

  // Expand any gltf_import root GUID transitively to all its derived child asset GUIDs.
  bool added = true;
  while (added) {
    added = false;
    for (const CatalogAssetInfo& info : report.catalogAssets) {
      if (info.ownerGltfGuid.has_value() && targetGuids.contains(*info.ownerGltfGuid)) {
        if (targetGuids.insert(info.guid).second) added = true;
      }
    }
  }

  std::vector<AssetReferenceUsage> impacted;
  for (const AssetReferenceUsage& usage : report.usages) {
    if (targetGuids.contains(usage.targetGuid)) impacted.push_back(usage);
  }
  return impacted;
}

atlantis::Result<std::vector<SceneEntityIndexEntry>, std::string> collectProjectSceneEntityIndices(
    const std::filesystem::path& projectRoot,
    const ProjectManifest& manifest,
    const std::optional<std::filesystem::path>& cookedCatalogPath) {
  using R = atlantis::Result<std::vector<SceneEntityIndexEntry>, std::string>;
  std::error_code ec;
  const fs::path catalogPath = projectRoot / fs::path(manifest.catalogSource);
  const auto catalogText = readTextFile(catalogPath);
  if (!catalogText.has_value()) {
    return R::Err("cannot read catalog source: " + catalogPath.generic_string());
  }
  auto parsedCatalog = as::parseAssetCatalogSource(*catalogText);
  if (parsedCatalog.isErr()) {
    return R::Err("failed to parse asset_catalog.txt: " + catalogPath.generic_string());
  }

  std::map<as::AssetGuid, SceneEntityIndexEntry> byScene;
  for (const as::CatalogSourceEntry& entry : parsedCatalog.value().entries()) {
    if (entry.type != as::CatalogAssetType::Scene) continue;
    const fs::path diskPath = resolveCatalogEntryFile(projectRoot, manifest, entry);
    if (!fs::is_regular_file(diskPath, ec)) continue;
    const auto text = readTextFile(diskPath);
    if (!text.has_value()) continue;
    auto parsed = as::parseSceneSource(*text);
    if (parsed.isErr()) continue;

    SceneEntityIndexEntry idx;
    idx.sceneGuid = entry.guid;
    idx.entities.reserve(parsed.value().nodes.size());
    std::map<std::uint32_t, as::EntityGuid> guidByNodeId;
    for (const as::ParsedSceneNode& node : parsed.value().nodes) {
      if (node.entityGuid != as::EntityGuid{}) guidByNodeId[node.nodeId] = node.entityGuid;
    }
    for (const as::ParsedSceneNode& node : parsed.value().nodes) {
      if (node.entityGuid == as::EntityGuid{}) continue;
      SceneNodeIndexEntry ne;
      ne.guid = node.entityGuid;
      if (node.parentNodeId.has_value()) {
        if (const auto pit = guidByNodeId.find(*node.parentNodeId); pit != guidByNodeId.end()) {
          ne.parentGuid = pit->second;
        }
      }
      ne.position[0] = node.transform.positionX;
      ne.position[1] = node.transform.positionY;
      ne.position[2] = node.transform.positionZ;
      ne.rotation[0] = node.transform.eulerXRadians;
      ne.rotation[1] = node.transform.eulerYRadians;
      ne.rotation[2] = node.transform.eulerZRadians;
      ne.scale[0] = node.transform.scaleX;
      ne.scale[1] = node.transform.scaleY;
      ne.scale[2] = node.transform.scaleZ;
      idx.entities.push_back(ne);
    }
    std::sort(idx.entities.begin(), idx.entities.end(), [](const SceneNodeIndexEntry& a, const SceneNodeIndexEntry& b) {
      return as::toString(a.guid) < as::toString(b.guid);
    });
    byScene[entry.guid] = std::move(idx);
  }

  // Supplement with any cooked scene artifacts (e.g. glTF-imported scenes) absent from plain .scene.txt entries.
  const fs::path cookedCatalog = cookedCatalogPath.has_value()
                                     ? *cookedCatalogPath
                                     : (projectRoot / fs::path(manifest.cookedDir) / "asset_catalog.txt");
  if (fs::is_regular_file(cookedCatalog, ec)) {
    if (const auto cookedText = readTextFile(cookedCatalog)) {
      if (auto records = as::parseAssetCatalogRecords(*cookedText); records.isOk()) {
        const fs::path cookedDir = cookedCatalog.parent_path();
        for (const as::AssetCatalogRecord& rec : records.value()) {
          if (rec.type != as::CatalogAssetType::Scene || byScene.contains(rec.guid)) continue;
          const fs::path artPath = cookedDir / fs::path(rec.artifact);
          const fs::path metaPath = cookedDir / fs::path(rec.metadata);
          auto decoded = as::decodeScene(artPath.string(), metaPath.string());
          if (decoded.isErr()) continue;
          const as::ValidatedSceneData& scene = decoded.value();
          SceneEntityIndexEntry idx;
          idx.sceneGuid = rec.guid;
          idx.entities.reserve(scene.nodeCount());
          for (std::size_t i = 0; i < scene.nodeCount(); ++i) {
            const as::ValidatedSceneNode& n = scene.node(i);
            SceneNodeIndexEntry ne;
            ne.guid = scene.entityGuid(i);
            if (const auto parentIdx = scene.parentOf(i); parentIdx.has_value()) {
              ne.parentGuid = scene.entityGuid(*parentIdx);
            }
            ne.position[0] = n.transform.positionX;
            ne.position[1] = n.transform.positionY;
            ne.position[2] = n.transform.positionZ;
            ne.rotation[0] = n.transform.eulerXRadians;
            ne.rotation[1] = n.transform.eulerYRadians;
            ne.rotation[2] = n.transform.eulerZRadians;
            ne.scale[0] = n.transform.scaleX;
            ne.scale[1] = n.transform.scaleY;
            ne.scale[2] = n.transform.scaleZ;
            idx.entities.push_back(ne);
          }
          std::sort(idx.entities.begin(), idx.entities.end(), [](const SceneNodeIndexEntry& a, const SceneNodeIndexEntry& b) {
            return as::toString(a.guid) < as::toString(b.guid);
          });
          byScene[rec.guid] = std::move(idx);
        }
      }
    }
  }

  std::vector<SceneEntityIndexEntry> result;
  result.reserve(byScene.size());
  for (auto& [_, v] : byScene) result.push_back(std::move(v));
  std::sort(result.begin(), result.end(), [](const SceneEntityIndexEntry& a, const SceneEntityIndexEntry& b) {
    return as::toString(a.sceneGuid) < as::toString(b.sceneGuid);
  });
  return R::Ok(std::move(result));
}

std::string serializeSceneEntityIndexJson(const std::vector<SceneEntityIndexEntry>& scenes) {
  std::ostringstream out;
  out.imbue(std::locale::classic());
  out.precision(9);
  out << "{\"scenes\":[";
  for (std::size_t si = 0; si < scenes.size(); ++si) {
    if (si > 0) out << ',';
    const SceneEntityIndexEntry& s = scenes[si];
    out << "{\"scene\":\"" << as::toString(s.sceneGuid) << "\",\"entities\":[";
    for (std::size_t ei = 0; ei < s.entities.size(); ++ei) {
      if (ei > 0) out << ',';
      const SceneNodeIndexEntry& e = s.entities[ei];
      out << "{\"guid\":\"" << as::toString(e.guid) << "\"";
      if (e.parentGuid.has_value()) {
        out << ",\"parent\":\"" << as::toString(*e.parentGuid) << "\"";
      }
      out << ",\"position\":[" << e.position[0] << ',' << e.position[1]
          << ',' << e.position[2] << "],\"rotation\":[" << e.rotation[0] << ',' << e.rotation[1] << ','
          << e.rotation[2] << "],\"scale\":[" << e.scale[0] << ',' << e.scale[1] << ',' << e.scale[2] << "]}";
    }
    out << "]}";
  }
  out << "]}\n";
  return out.str();
}

std::string serializeDiagnosticsJson(
    const ProjectReferenceReport& report,
    std::optional<std::string_view> impactQuery,
    const std::vector<AssetReferenceUsage>* impactMatches,
    bool componentsHealthy,
    std::optional<std::string_view> componentDiagnosticsArrayJson,
    std::optional<std::string_view> componentImpactsArrayJson) {
  std::ostringstream out;
  const bool overallOk = report.healthy() && componentsHealthy;
  out << "{\"schema\":\"" << ProjectReferenceReport::kSchemaId << "\",\"ok\":" << (overallOk ? "true" : "false")
      << ",\"project\":\"" << jsonEscape(report.projectName) << "\",\"missingSources\":[";
  for (std::size_t i = 0; i < report.missingSources.size(); ++i) {
    if (i > 0) out << ',';
    const MissingSourceEntry& m = report.missingSources[i];
    out << "{\"guid\":\"" << as::toString(m.guid) << "\",\"type\":\"" << jsonEscape(m.type)
        << "\",\"root\":\"" << jsonEscape(m.root) << "\",\"path\":\"" << jsonEscape(m.logicalPath)
        << "\",\"expectedFile\":\"" << jsonEscape(m.expectedFile) << "\"}";
  }
  out << "],\"brokenReferences\":[";
  for (std::size_t i = 0; i < report.brokenReferences.size(); ++i) {
    if (i > 0) out << ',';
    const BrokenReferenceEntry& b = report.brokenReferences[i];
    out << "{\"ownerPath\":\"" << jsonEscape(b.ownerPath) << "\",\"ownerKind\":\"" << jsonEscape(b.ownerKind)
        << "\",\"nodeId\":" << b.nodeId << ",\"nodeGuid\":\"" << jsonEscape(b.nodeGuid)
        << "\",\"field\":\"" << jsonEscape(b.field) << "\",\"targetGuid\":\"" << as::toString(b.targetGuid)
        << "\",\"reason\":\"" << toString(b.reason) << "\",\"detail\":\"" << jsonEscape(b.detail) << "\"}";
  }
  out << "]";
  if (componentDiagnosticsArrayJson.has_value()) {
    out << ",\"componentDiagnostics\":" << *componentDiagnosticsArrayJson;
  }
  if (impactQuery.has_value() && impactMatches != nullptr) {
    out << ",\"impactQuery\":\"" << jsonEscape(*impactQuery) << "\",\"impactedNodes\":[";
    for (std::size_t i = 0; i < impactMatches->size(); ++i) {
      if (i > 0) out << ',';
      writeUsageJson(out, (*impactMatches)[i]);
    }
    out << "]";
    if (componentImpactsArrayJson.has_value()) {
      out << ",\"impactedComponents\":" << *componentImpactsArrayJson;
    }
  }
  out << "}\n";
  return out.str();
}

}  // namespace atlantis::tools::project_model
