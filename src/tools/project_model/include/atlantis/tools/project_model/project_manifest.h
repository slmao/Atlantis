#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/result.h>
#include <atlantis/tools/project_model/semver.h>

#include <filesystem>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::tools::project_model {

struct SdkManifest;

struct ProjectGameplayConfig {
  std::string launcherProject;
  std::string logicProject;
  std::string logicAssembly;
};

// Parsed representation of atlantis.project.json (schemaVersion 1).
struct ProjectManifest {
  static constexpr int kCurrentSchemaVersion = 1;

  int schemaVersion = kCurrentSchemaVersion;
  std::string name;
  SemVer engineVersion;
  std::string entryScene;
  atlantis::asset_system::AssetGuid entrySceneGuid;
  std::string assetsRoot;
  std::string catalogSource;
  std::string cookedDir;
  ProjectGameplayConfig gameplay;
  // Spec 0329 R5: optional texture cook settings ("auto"|"bc7"|"astc4x4"|"none", default "auto" + mips on).
  std::string textureCompression = "auto";
  bool generateMipmaps = true;
  // Spec 0373 R1 / ADR 0403 D1: optional safe relative file/directory paths staged into Win & Android packages.
  std::vector<std::string> runtimeData;
};

enum class ProjectManifestErrorCode {
  FileNotFound,
  FileReadFailed,
  MalformedJson,
  UnsupportedSchemaVersion,
  MissingField,
  InvalidField,
  InvalidRelativePath,
  InvalidSemVer,
  InvalidGuid,
  VersionIncompatible,
  MissingFile,
  CatalogInvalid,
  EntrySceneGuidMismatch,
};

struct ProjectManifestError {
  ProjectManifestErrorCode code = ProjectManifestErrorCode::MalformedJson;
  std::string message;
};

[[nodiscard]] std::string_view toString(ProjectManifestErrorCode code) noexcept;
[[nodiscard]] atlantis::Result<ProjectManifest, ProjectManifestError> parseProjectManifest(std::string_view jsonText);
[[nodiscard]] atlantis::Result<ProjectManifest, ProjectManifestError> loadProjectManifest(
    const std::filesystem::path& manifestPath);
// Validates declared project files, catalogSource GUID match, and optional SDK SemVer lock.
[[nodiscard]] atlantis::Result<bool, ProjectManifestError> validateProjectOnDisk(
    const std::filesystem::path& projectRoot, const ProjectManifest& manifest, const SdkManifest* sdk = nullptr);

}  // namespace atlantis::tools::project_model
