#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/result.h>
#include <atlantis/tools/project_model/project_manifest.h>

#include <cstdint>
#include <filesystem>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::tools::project_model {

enum class BrokenRefReason {
  MissingFromCatalog,
  SourceDeleted,
  EntrySceneInvalid,
  OwnerParseFailed,
};

struct CatalogAssetInfo {
  atlantis::asset_system::AssetGuid guid;
  std::string type;
  std::string root;
  std::string logicalPath;
  std::string subKey;
  std::optional<atlantis::asset_system::AssetGuid> ownerGltfGuid;
  bool sourceExists = true;
};

struct MissingSourceEntry {
  atlantis::asset_system::AssetGuid guid;
  std::string type;
  std::string root;
  std::string logicalPath;
  std::string expectedFile;
};

struct AssetReferenceUsage {
  std::string ownerPath;
  std::string ownerKind;
  std::uint32_t nodeId = 0;
  std::string nodeGuid;
  std::string field;
  atlantis::asset_system::AssetGuid targetGuid;
};

struct BrokenReferenceEntry {
  std::string ownerPath;
  std::string ownerKind;
  std::uint32_t nodeId = 0;
  std::string nodeGuid;
  std::string field;
  atlantis::asset_system::AssetGuid targetGuid;
  BrokenRefReason reason = BrokenRefReason::MissingFromCatalog;
  std::string detail;
};

// Complete offline asset reference and broken-reference report (Spec 0209 R2, atlantis.project_diagnostics/1).
struct ProjectReferenceReport {
  static constexpr std::string_view kSchemaId = "atlantis.project_diagnostics/1";

  std::string projectName;
  std::vector<CatalogAssetInfo> catalogAssets;
  std::vector<MissingSourceEntry> missingSources;
  std::vector<AssetReferenceUsage> usages;
  std::vector<BrokenReferenceEntry> brokenReferences;

  [[nodiscard]] bool healthy() const noexcept { return missingSources.empty() && brokenReferences.empty(); }
};

[[nodiscard]] std::string_view toString(BrokenRefReason reason) noexcept;

// Scans catalog source, optional cooked catalog (for glTF-derived child GUIDs), scenes, and materials offline.
[[nodiscard]] atlantis::Result<ProjectReferenceReport, std::string> analyzeProjectReferences(
    const std::filesystem::path& projectRoot,
    const ProjectManifest& manifest,
    const std::optional<std::filesystem::path>& cookedCatalogPath = std::nullopt);

// Resolves a GUID or relative path (including a glTF root transitively through its children) to impacted usages.
[[nodiscard]] std::vector<AssetReferenceUsage> queryDeletionImpact(
    const ProjectReferenceReport& report, std::string_view guidOrPath);

// Serializes the report (and optional deletion-impact slice) as deterministic atlantis.project_diagnostics/1 JSON.
[[nodiscard]] std::string serializeDiagnosticsJson(
    const ProjectReferenceReport& report,
    std::optional<std::string_view> impactQuery = std::nullopt,
    const std::vector<AssetReferenceUsage>* impactMatches = nullptr);

}  // namespace atlantis::tools::project_model
