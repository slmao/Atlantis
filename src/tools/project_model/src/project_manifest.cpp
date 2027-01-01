#include <atlantis/tools/project_model/project_manifest.h>

#include <atlantis/asset_system/asset_catalog_source.h>
#include <atlantis/tools/project_model/sdk_manifest.h>

#include "json_util.h"

#include <cmath>
#include <fstream>
#include <set>
#include <sstream>

namespace atlantis::tools::project_model {

namespace {

using detail::JsonValue;
using ResultType = atlantis::Result<ProjectManifest, ProjectManifestError>;
using ValidateResult = atlantis::Result<bool, ProjectManifestError>;

[[nodiscard]] ProjectManifestError makeError(ProjectManifestErrorCode code, std::string message) {
  return ProjectManifestError{code, std::move(message)};
}

[[nodiscard]] bool readRequiredString(const JsonValue& obj, std::string_view key, std::string& out,
                                      ProjectManifestError& err) {
  const JsonValue* v = obj.find(key);
  if (v == nullptr) {
    err = makeError(ProjectManifestErrorCode::MissingField, "missing required field: " + std::string(key));
    return false;
  }
  if (!v->isString() || v->asString().empty()) {
    err = makeError(ProjectManifestErrorCode::InvalidField, "field must be a non-empty string: " + std::string(key));
    return false;
  }
  out = v->asString();
  return true;
}

[[nodiscard]] bool readRequiredSafePath(const JsonValue& obj, std::string_view key, std::string& out,
                                        ProjectManifestError& err) {
  if (!readRequiredString(obj, key, out, err)) return false;
  if (!isSafeRelativePath(out)) {
    err = makeError(ProjectManifestErrorCode::InvalidRelativePath,
                    "field must be a safe relative forward-slash path: " + std::string(key));
    return false;
  }
  return true;
}

[[nodiscard]] bool readTextFile(const std::filesystem::path& path, std::string& out, ProjectManifestError& err) {
  std::error_code ec;
  if (!std::filesystem::exists(path, ec)) {
    err = makeError(ProjectManifestErrorCode::FileNotFound, "file not found: " + path.generic_string());
    return false;
  }
  std::ifstream in(path, std::ios::binary);
  if (!in) {
    err = makeError(ProjectManifestErrorCode::FileReadFailed, "cannot open file: " + path.generic_string());
    return false;
  }
  std::ostringstream ss;
  ss << in.rdbuf();
  if (!in && !in.eof()) {
    err = makeError(ProjectManifestErrorCode::FileReadFailed, "failed reading file: " + path.generic_string());
    return false;
  }
  out = ss.str();
  return true;
}

}  // namespace

std::string_view toString(ProjectManifestErrorCode code) noexcept {
  switch (code) {
    case ProjectManifestErrorCode::FileNotFound: return "FileNotFound";
    case ProjectManifestErrorCode::FileReadFailed: return "FileReadFailed";
    case ProjectManifestErrorCode::MalformedJson: return "MalformedJson";
    case ProjectManifestErrorCode::UnsupportedSchemaVersion: return "UnsupportedSchemaVersion";
    case ProjectManifestErrorCode::MissingField: return "MissingField";
    case ProjectManifestErrorCode::InvalidField: return "InvalidField";
    case ProjectManifestErrorCode::InvalidRelativePath: return "InvalidRelativePath";
    case ProjectManifestErrorCode::InvalidSemVer: return "InvalidSemVer";
    case ProjectManifestErrorCode::InvalidGuid: return "InvalidGuid";
    case ProjectManifestErrorCode::VersionIncompatible: return "VersionIncompatible";
    case ProjectManifestErrorCode::MissingFile: return "MissingFile";
    case ProjectManifestErrorCode::CatalogInvalid: return "CatalogInvalid";
    case ProjectManifestErrorCode::EntrySceneGuidMismatch: return "EntrySceneGuidMismatch";
  }
  return "Unknown";
}

ResultType parseProjectManifest(std::string_view jsonText) {
  auto parsed = detail::parseJson(jsonText);
  if (parsed.isErr()) return ResultType::Err(makeError(ProjectManifestErrorCode::MalformedJson, parsed.error()));
  const JsonValue& root = parsed.value();
  if (!root.isObject()) {
    return ResultType::Err(makeError(ProjectManifestErrorCode::MalformedJson, "root JSON value must be an object"));
  }

  const JsonValue* sv = root.find("schemaVersion");
  if (sv == nullptr) {
    return ResultType::Err(makeError(ProjectManifestErrorCode::MissingField, "missing required field: schemaVersion"));
  }
  if (!sv->isNumber() || std::floor(sv->asNumber()) != sv->asNumber()) {
    return ResultType::Err(makeError(ProjectManifestErrorCode::InvalidField, "schemaVersion must be an integer"));
  }
  const int schemaVersion = static_cast<int>(sv->asNumber());
  if (schemaVersion != ProjectManifest::kCurrentSchemaVersion) {
    return ResultType::Err(makeError(ProjectManifestErrorCode::UnsupportedSchemaVersion,
                                     "unsupported schemaVersion: " + std::to_string(schemaVersion)));
  }

  ProjectManifest manifest;
  manifest.schemaVersion = schemaVersion;
  ProjectManifestError err;

  if (!readRequiredString(root, "name", manifest.name, err)) return ResultType::Err(err);

  std::string versionText;
  if (!readRequiredString(root, "engineVersion", versionText, err)) return ResultType::Err(err);
  const auto semver = parseSemVer(versionText);
  if (!semver.has_value()) {
    return ResultType::Err(makeError(ProjectManifestErrorCode::InvalidSemVer, "invalid engineVersion: " + versionText));
  }
  manifest.engineVersion = *semver;

  if (!readRequiredSafePath(root, "entryScene", manifest.entryScene, err)) return ResultType::Err(err);

  std::string guidText;
  if (!readRequiredString(root, "entrySceneGuid", guidText, err)) return ResultType::Err(err);
  auto parsedGuid = atlantis::asset_system::parseAssetGuid(guidText);
  if (parsedGuid.isErr()) {
    return ResultType::Err(makeError(ProjectManifestErrorCode::InvalidGuid, "invalid entrySceneGuid: " + guidText));
  }
  manifest.entrySceneGuid = parsedGuid.value();

  if (!readRequiredSafePath(root, "assetsRoot", manifest.assetsRoot, err)) return ResultType::Err(err);
  if (!readRequiredSafePath(root, "catalogSource", manifest.catalogSource, err)) return ResultType::Err(err);
  if (!readRequiredSafePath(root, "cookedDir", manifest.cookedDir, err)) return ResultType::Err(err);

  const JsonValue* gameplay = root.find("gameplay");
  if (gameplay == nullptr) {
    return ResultType::Err(makeError(ProjectManifestErrorCode::MissingField, "missing required field: gameplay"));
  }
  if (!gameplay->isObject()) {
    return ResultType::Err(makeError(ProjectManifestErrorCode::InvalidField, "gameplay must be a JSON object"));
  }
  if (!readRequiredSafePath(*gameplay, "launcherProject", manifest.gameplay.launcherProject, err)) {
    return ResultType::Err(err);
  }
  if (!readRequiredSafePath(*gameplay, "logicProject", manifest.gameplay.logicProject, err)) {
    return ResultType::Err(err);
  }
  if (!readRequiredString(*gameplay, "logicAssembly", manifest.gameplay.logicAssembly, err)) {
    return ResultType::Err(err);
  }

  // Spec 0329 R5: optional textureCompression ("auto"|"bc7"|"astc4x4"|"none"|"rgba8") and generateMipmaps (bool).
  if (const JsonValue* tc = root.find("textureCompression"); tc != nullptr) {
    if (!tc->isString()) {
      return ResultType::Err(makeError(ProjectManifestErrorCode::InvalidField,
                                       "textureCompression must be a string (auto|bc7|astc4x4|none)"));
    }
    const std::string& val = tc->asString();
    if (val != "auto" && val != "bc7" && val != "astc4x4" && val != "none" && val != "rgba8") {
      return ResultType::Err(makeError(ProjectManifestErrorCode::InvalidField,
                                       "invalid textureCompression value: " + val));
    }
    manifest.textureCompression = val;
  }
  if (const JsonValue* gm = root.find("generateMipmaps"); gm != nullptr) {
    if (!gm->isBool()) {
      return ResultType::Err(makeError(ProjectManifestErrorCode::InvalidField,
                                       "generateMipmaps must be a boolean"));
    }
    manifest.generateMipmaps = gm->asBool();
  }

  // Spec 0373 R1 / ADR 0403 D1: optional runtimeData array of safe relative file/directory paths.
  if (const JsonValue* rd = root.find("runtimeData"); rd != nullptr) {
    if (!rd->isArray()) {
      return ResultType::Err(makeError(ProjectManifestErrorCode::InvalidField,
                                       "runtimeData must be an array of safe relative paths"));
    }
    std::set<std::string> seen;
    for (const JsonValue& item : rd->asArray()) {
      if (!item.isString() || item.asString().empty()) {
        return ResultType::Err(makeError(ProjectManifestErrorCode::InvalidField,
                                         "runtimeData entries must be non-empty strings"));
      }
      const std::string& rel = item.asString();
      if (!isSafeRelativePath(rel)) {
        return ResultType::Err(makeError(ProjectManifestErrorCode::InvalidRelativePath,
                                         "runtimeData entry must be a safe relative forward-slash path: " + rel));
      }
      if (seen.insert(rel).second) manifest.runtimeData.push_back(rel);
    }
  }

  return ResultType::Ok(std::move(manifest));
}

ResultType loadProjectManifest(const std::filesystem::path& manifestPath) {
  std::string text;
  ProjectManifestError err;
  if (!readTextFile(manifestPath, text, err)) return ResultType::Err(err);
  return parseProjectManifest(text);
}

ValidateResult validateProjectOnDisk(const std::filesystem::path& projectRoot, const ProjectManifest& manifest,
                                     const SdkManifest* sdk) {
  if (sdk != nullptr && !isEngineVersionCompatible(sdk->engineVersion, manifest.engineVersion)) {
    return ValidateResult::Err(makeError(ProjectManifestErrorCode::VersionIncompatible,
                                         "project requires engine " + toString(manifest.engineVersion) +
                                             " but SDK is " + toString(sdk->engineVersion)));
  }

  std::error_code ec;
  const auto checkExists = [&](const std::string& rel, bool expectDir) -> std::optional<ProjectManifestError> {
    const std::filesystem::path p = projectRoot / std::filesystem::path(rel);
    if (!std::filesystem::exists(p, ec)) {
      return makeError(ProjectManifestErrorCode::MissingFile, "missing project path: " + rel);
    }
    if (expectDir && !std::filesystem::is_directory(p, ec)) {
      return makeError(ProjectManifestErrorCode::MissingFile, "expected directory: " + rel);
    }
    if (!expectDir && !std::filesystem::is_regular_file(p, ec)) {
      return makeError(ProjectManifestErrorCode::MissingFile, "expected file: " + rel);
    }
    return std::nullopt;
  };

  if (auto e = checkExists(manifest.assetsRoot, true)) return ValidateResult::Err(*e);
  if (auto e = checkExists(manifest.catalogSource, false)) return ValidateResult::Err(*e);
  if (auto e = checkExists(manifest.entryScene, false)) return ValidateResult::Err(*e);
  if (auto e = checkExists(manifest.gameplay.launcherProject, false)) return ValidateResult::Err(*e);
  if (auto e = checkExists(manifest.gameplay.logicProject, false)) return ValidateResult::Err(*e);

  for (const std::string& rel : manifest.runtimeData) {
    const std::filesystem::path p = projectRoot / std::filesystem::path(rel);
    if (!std::filesystem::exists(p, ec) ||
        (!std::filesystem::is_regular_file(p, ec) && !std::filesystem::is_directory(p, ec))) {
      return ValidateResult::Err(
          makeError(ProjectManifestErrorCode::MissingFile, "missing runtimeData path: " + rel));
    }
  }

  std::string catalogText;
  ProjectManifestError readErr;
  if (!readTextFile(projectRoot / std::filesystem::path(manifest.catalogSource), catalogText, readErr)) {
    return ValidateResult::Err(readErr);
  }
  auto catalog = atlantis::asset_system::parseAssetCatalogSource(catalogText);
  if (catalog.isErr()) {
    return ValidateResult::Err(makeError(ProjectManifestErrorCode::CatalogInvalid,
                                         "failed to parse catalogSource: " + manifest.catalogSource));
  }

  const auto* entry = catalog.value().find(manifest.entrySceneGuid);
  if (entry == nullptr || entry->type != atlantis::asset_system::CatalogAssetType::Scene) {
    return ValidateResult::Err(makeError(ProjectManifestErrorCode::EntrySceneGuidMismatch,
                                         "entrySceneGuid not registered as scene in catalogSource"));
  }

  // Entry scene path under assetsRoot must match catalog logical path.
  const std::string expectedRel = manifest.assetsRoot + "/" + entry->path;
  if (expectedRel != manifest.entryScene) {
    return ValidateResult::Err(makeError(ProjectManifestErrorCode::EntrySceneGuidMismatch,
                                         "entryScene '" + manifest.entryScene + "' does not match catalog path '" +
                                             expectedRel + "'"));
  }
  return ValidateResult::Ok(true);
}

}  // namespace atlantis::tools::project_model
