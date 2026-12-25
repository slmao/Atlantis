#pragma once

#include <atlantis/result.h>
#include <atlantis/tools/project_model/semver.h>

#include <filesystem>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::tools::project_model {

struct SdkToolsPaths {
  std::string runtime;
  std::string cli;
  std::string assetCooker;
  std::string gltfImporter;
  std::string doctor;
  std::optional<std::string> editor;
  std::optional<std::string> componentsTool;
  std::optional<std::string> uiTool;
  std::optional<std::string> animTool;
  std::optional<std::string> vfxTool;
};

struct SdkAssetsPaths {
  std::string minimalCube;
  std::string minimalCubeMeta;
  std::string defaultEnvironment;
  std::string defaultEnvironmentMeta;
};

struct SdkManagedPaths {
  std::string gameplayAssembly;
  std::string msbuildProps;
};

struct SdkTemplatesPaths {
  std::string blankCsharp;
};

struct SdkAndroidPaths {
  std::optional<std::string> runtimeCapiArm64;
  std::optional<std::string> validationLayerArm64;
  std::optional<std::string> hostActivitySource;
};

// Parsed representation of sdk_manifest.json (schemaVersion 1).
struct SdkManifest {
  static constexpr int kCurrentSchemaVersion = 1;

  int schemaVersion = kCurrentSchemaVersion;
  SemVer engineVersion;
  std::string gitCommit;
  std::string platform;
  std::string configuration;
  SemVer dotnetSdk;
  std::string shaderManifest;
  SdkToolsPaths tools;
  SdkAssetsPaths assets;
  SdkManagedPaths managed;
  SdkTemplatesPaths templates;
  std::optional<SdkAndroidPaths> android;
};

enum class SdkManifestErrorCode {
  FileNotFound,
  FileReadFailed,
  MalformedJson,
  UnsupportedSchemaVersion,
  MissingField,
  InvalidField,
  InvalidRelativePath,
  InvalidSemVer,
  MissingFile,
  ShaderManifestInvalid,
};

struct SdkManifestError {
  SdkManifestErrorCode code = SdkManifestErrorCode::MalformedJson;
  std::string message;
};

[[nodiscard]] std::string_view toString(SdkManifestErrorCode code) noexcept;
[[nodiscard]] atlantis::Result<SdkManifest, SdkManifestError> parseSdkManifest(std::string_view jsonText);
[[nodiscard]] atlantis::Result<SdkManifest, SdkManifestError> loadSdkManifest(
    const std::filesystem::path& manifestPath);
// Verifies all declared SDK artifacts and every SPIR-V/reflection entry in shader_manifest.json.
[[nodiscard]] atlantis::Result<std::size_t, SdkManifestError> validateSdkOnDisk(
    const std::filesystem::path& sdkRoot, const SdkManifest& manifest);

}  // namespace atlantis::tools::project_model
