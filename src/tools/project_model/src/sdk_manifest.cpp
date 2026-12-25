#include <atlantis/tools/project_model/sdk_manifest.h>

#include <atlantis/shader_system/shader_manifest.h>

#include "json_util.h"

#include <cmath>
#include <fstream>
#include <sstream>

namespace atlantis::tools::project_model {

namespace {

using detail::JsonValue;
using ResultType = atlantis::Result<SdkManifest, SdkManifestError>;
using DiskResult = atlantis::Result<std::size_t, SdkManifestError>;

[[nodiscard]] SdkManifestError makeError(SdkManifestErrorCode code, std::string message) {
  return SdkManifestError{code, std::move(message)};
}

[[nodiscard]] bool readRequiredString(const JsonValue& obj, std::string_view key, std::string& out,
                                      SdkManifestError& err) {
  const JsonValue* v = obj.find(key);
  if (v == nullptr) {
    err = makeError(SdkManifestErrorCode::MissingField, "missing required field: " + std::string(key));
    return false;
  }
  if (!v->isString() || v->asString().empty()) {
    err = makeError(SdkManifestErrorCode::InvalidField, "field must be a non-empty string: " + std::string(key));
    return false;
  }
  out = v->asString();
  return true;
}

[[nodiscard]] bool readRequiredSafePath(const JsonValue& obj, std::string_view key, std::string& out,
                                        SdkManifestError& err) {
  if (!readRequiredString(obj, key, out, err)) return false;
  if (!isSafeRelativePath(out)) {
    err = makeError(SdkManifestErrorCode::InvalidRelativePath,
                    "field must be a safe relative forward-slash path: " + std::string(key));
    return false;
  }
  return true;
}

[[nodiscard]] bool readOptionalSafePath(const JsonValue& obj, std::string_view key, std::optional<std::string>& out,
                                        SdkManifestError& err) {
  const JsonValue* v = obj.find(key);
  if (v == nullptr || v->isNull()) {
    out = std::nullopt;
    return true;
  }
  if (!v->isString() || v->asString().empty()) {
    err = makeError(SdkManifestErrorCode::InvalidField, "optional path must be null or non-empty string: " + std::string(key));
    return false;
  }
  if (!isSafeRelativePath(v->asString())) {
    err = makeError(SdkManifestErrorCode::InvalidRelativePath,
                    "field must be a safe relative forward-slash path: " + std::string(key));
    return false;
  }
  out = v->asString();
  return true;
}

[[nodiscard]] const JsonValue* requireObject(const JsonValue& parent, std::string_view key, SdkManifestError& err) {
  const JsonValue* v = parent.find(key);
  if (v == nullptr) {
    err = makeError(SdkManifestErrorCode::MissingField, "missing required field: " + std::string(key));
    return nullptr;
  }
  if (!v->isObject()) {
    err = makeError(SdkManifestErrorCode::InvalidField, "field must be a JSON object: " + std::string(key));
    return nullptr;
  }
  return v;
}

}  // namespace

std::string_view toString(SdkManifestErrorCode code) noexcept {
  switch (code) {
    case SdkManifestErrorCode::FileNotFound: return "FileNotFound";
    case SdkManifestErrorCode::FileReadFailed: return "FileReadFailed";
    case SdkManifestErrorCode::MalformedJson: return "MalformedJson";
    case SdkManifestErrorCode::UnsupportedSchemaVersion: return "UnsupportedSchemaVersion";
    case SdkManifestErrorCode::MissingField: return "MissingField";
    case SdkManifestErrorCode::InvalidField: return "InvalidField";
    case SdkManifestErrorCode::InvalidRelativePath: return "InvalidRelativePath";
    case SdkManifestErrorCode::InvalidSemVer: return "InvalidSemVer";
    case SdkManifestErrorCode::MissingFile: return "MissingFile";
    case SdkManifestErrorCode::ShaderManifestInvalid: return "ShaderManifestInvalid";
  }
  return "Unknown";
}

ResultType parseSdkManifest(std::string_view jsonText) {
  auto parsed = detail::parseJson(jsonText);
  if (parsed.isErr()) return ResultType::Err(makeError(SdkManifestErrorCode::MalformedJson, parsed.error()));
  const JsonValue& root = parsed.value();
  if (!root.isObject()) {
    return ResultType::Err(makeError(SdkManifestErrorCode::MalformedJson, "root JSON value must be an object"));
  }

  const JsonValue* sv = root.find("schemaVersion");
  if (sv == nullptr) {
    return ResultType::Err(makeError(SdkManifestErrorCode::MissingField, "missing required field: schemaVersion"));
  }
  if (!sv->isNumber() || std::floor(sv->asNumber()) != sv->asNumber()) {
    return ResultType::Err(makeError(SdkManifestErrorCode::InvalidField, "schemaVersion must be an integer"));
  }
  const int schemaVersion = static_cast<int>(sv->asNumber());
  if (schemaVersion != SdkManifest::kCurrentSchemaVersion) {
    return ResultType::Err(makeError(SdkManifestErrorCode::UnsupportedSchemaVersion,
                                     "unsupported schemaVersion: " + std::to_string(schemaVersion)));
  }

  SdkManifest manifest;
  manifest.schemaVersion = schemaVersion;
  SdkManifestError err;

  std::string verText;
  if (!readRequiredString(root, "engineVersion", verText, err)) return ResultType::Err(err);
  const auto engineVer = parseSemVer(verText);
  if (!engineVer.has_value()) {
    return ResultType::Err(makeError(SdkManifestErrorCode::InvalidSemVer, "invalid engineVersion: " + verText));
  }
  manifest.engineVersion = *engineVer;

  if (!readRequiredString(root, "gitCommit", manifest.gitCommit, err)) return ResultType::Err(err);
  if (!readRequiredString(root, "platform", manifest.platform, err)) return ResultType::Err(err);
  if (!readRequiredString(root, "configuration", manifest.configuration, err)) return ResultType::Err(err);

  std::string dotnetText;
  if (!readRequiredString(root, "dotnetSdk", dotnetText, err)) return ResultType::Err(err);
  const auto dotnetVer = parseSemVer(dotnetText);
  if (!dotnetVer.has_value()) {
    return ResultType::Err(makeError(SdkManifestErrorCode::InvalidSemVer, "invalid dotnetSdk: " + dotnetText));
  }
  manifest.dotnetSdk = *dotnetVer;

  if (!readRequiredSafePath(root, "shaderManifest", manifest.shaderManifest, err)) return ResultType::Err(err);

  const JsonValue* tools = requireObject(root, "tools", err);
  if (tools == nullptr) return ResultType::Err(err);
  if (!readRequiredSafePath(*tools, "runtime", manifest.tools.runtime, err)) return ResultType::Err(err);
  if (!readRequiredSafePath(*tools, "cli", manifest.tools.cli, err)) return ResultType::Err(err);
  if (!readRequiredSafePath(*tools, "assetCooker", manifest.tools.assetCooker, err)) return ResultType::Err(err);
  if (!readRequiredSafePath(*tools, "gltfImporter", manifest.tools.gltfImporter, err)) return ResultType::Err(err);
  if (!readRequiredSafePath(*tools, "doctor", manifest.tools.doctor, err)) return ResultType::Err(err);
  if (!readOptionalSafePath(*tools, "editor", manifest.tools.editor, err)) return ResultType::Err(err);
  if (!readOptionalSafePath(*tools, "componentsTool", manifest.tools.componentsTool, err)) return ResultType::Err(err);
  if (!readOptionalSafePath(*tools, "uiTool", manifest.tools.uiTool, err)) return ResultType::Err(err);
  if (!readOptionalSafePath(*tools, "animTool", manifest.tools.animTool, err)) return ResultType::Err(err);
  if (!readOptionalSafePath(*tools, "vfxTool", manifest.tools.vfxTool, err)) return ResultType::Err(err);

  const JsonValue* assets = requireObject(root, "assets", err);
  if (assets == nullptr) return ResultType::Err(err);
  if (!readRequiredSafePath(*assets, "minimalCube", manifest.assets.minimalCube, err)) return ResultType::Err(err);
  if (!readRequiredSafePath(*assets, "minimalCubeMeta", manifest.assets.minimalCubeMeta, err)) return ResultType::Err(err);
  if (!readRequiredSafePath(*assets, "defaultEnvironment", manifest.assets.defaultEnvironment, err)) {
    return ResultType::Err(err);
  }
  if (!readRequiredSafePath(*assets, "defaultEnvironmentMeta", manifest.assets.defaultEnvironmentMeta, err)) {
    return ResultType::Err(err);
  }

  const JsonValue* managed = requireObject(root, "managedAssemblies", err);
  if (managed == nullptr) return ResultType::Err(err);
  if (!readRequiredSafePath(*managed, "gameplay", manifest.managed.gameplayAssembly, err)) return ResultType::Err(err);
  if (!readRequiredSafePath(*managed, "msbuildProps", manifest.managed.msbuildProps, err)) return ResultType::Err(err);

  const JsonValue* templates = requireObject(root, "templates", err);
  if (templates == nullptr) return ResultType::Err(err);
  if (!readRequiredSafePath(*templates, "blankCsharp", manifest.templates.blankCsharp, err)) return ResultType::Err(err);

  if (const JsonValue* androidObj = root.find("android"); androidObj != nullptr && !androidObj->isNull()) {
    if (!androidObj->isObject()) {
      return ResultType::Err(makeError(SdkManifestErrorCode::InvalidField, "field must be a JSON object: android"));
    }
    SdkAndroidPaths androidPaths;
    if (!readOptionalSafePath(*androidObj, "runtimeCapiArm64", androidPaths.runtimeCapiArm64, err)) {
      return ResultType::Err(err);
    }
    if (!readOptionalSafePath(*androidObj, "validationLayerArm64", androidPaths.validationLayerArm64, err)) {
      return ResultType::Err(err);
    }
    if (!readOptionalSafePath(*androidObj, "hostActivitySource", androidPaths.hostActivitySource, err)) {
      return ResultType::Err(err);
    }
    manifest.android = std::move(androidPaths);
  }

  return ResultType::Ok(std::move(manifest));
}

ResultType loadSdkManifest(const std::filesystem::path& manifestPath) {
  std::error_code ec;
  if (!std::filesystem::exists(manifestPath, ec)) {
    return ResultType::Err(makeError(SdkManifestErrorCode::FileNotFound,
                                     "sdk_manifest.json not found: " + manifestPath.generic_string()));
  }
  std::ifstream in(manifestPath, std::ios::binary);
  if (!in) {
    return ResultType::Err(makeError(SdkManifestErrorCode::FileReadFailed,
                                     "cannot open sdk_manifest.json: " + manifestPath.generic_string()));
  }
  std::ostringstream ss;
  ss << in.rdbuf();
  return parseSdkManifest(ss.str());
}

DiskResult validateSdkOnDisk(const std::filesystem::path& sdkRoot, const SdkManifest& manifest) {
  std::error_code ec;
  const auto checkPath = [&](const std::string& rel, bool expectDir) -> std::optional<SdkManifestError> {
    const std::filesystem::path p = sdkRoot / std::filesystem::path(rel);
    if (!std::filesystem::exists(p, ec)) {
      return makeError(SdkManifestErrorCode::MissingFile, "missing SDK file: " + rel);
    }
    if (expectDir && !std::filesystem::is_directory(p, ec)) {
      return makeError(SdkManifestErrorCode::MissingFile, "expected SDK directory: " + rel);
    }
    if (!expectDir && !std::filesystem::is_regular_file(p, ec)) {
      return makeError(SdkManifestErrorCode::MissingFile, "expected SDK regular file: " + rel);
    }
    return std::nullopt;
  };

  if (auto e = checkPath(manifest.shaderManifest, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.tools.runtime, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.tools.cli, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.tools.assetCooker, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.tools.gltfImporter, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.tools.doctor, false)) return DiskResult::Err(*e);
  if (manifest.tools.editor.has_value()) {
    if (auto e = checkPath(*manifest.tools.editor, false)) return DiskResult::Err(*e);
  }
  if (manifest.tools.componentsTool.has_value()) {
    if (auto e = checkPath(*manifest.tools.componentsTool, false)) return DiskResult::Err(*e);
  }
  if (manifest.tools.uiTool.has_value()) {
    if (auto e = checkPath(*manifest.tools.uiTool, false)) return DiskResult::Err(*e);
  }
  if (manifest.tools.animTool.has_value()) {
    if (auto e = checkPath(*manifest.tools.animTool, false)) return DiskResult::Err(*e);
  }
  if (manifest.tools.vfxTool.has_value()) {
    if (auto e = checkPath(*manifest.tools.vfxTool, false)) return DiskResult::Err(*e);
  }
  if (auto e = checkPath(manifest.assets.minimalCube, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.assets.minimalCubeMeta, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.assets.defaultEnvironment, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.assets.defaultEnvironmentMeta, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.managed.gameplayAssembly, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.managed.msbuildProps, false)) return DiskResult::Err(*e);
  if (auto e = checkPath(manifest.templates.blankCsharp, true)) return DiskResult::Err(*e);
  if (manifest.android.has_value()) {
    if (manifest.android->runtimeCapiArm64.has_value()) {
      if (auto e = checkPath(*manifest.android->runtimeCapiArm64, false)) return DiskResult::Err(*e);
    }
    if (manifest.android->validationLayerArm64.has_value()) {
      if (auto e = checkPath(*manifest.android->validationLayerArm64, false)) return DiskResult::Err(*e);
    }
    if (manifest.android->hostActivitySource.has_value()) {
      if (auto e = checkPath(*manifest.android->hostActivitySource, false)) return DiskResult::Err(*e);
    }
  }

  auto shaders = atlantis::shader_system::loadShaderManifest(sdkRoot / std::filesystem::path(manifest.shaderManifest));
  if (shaders.isErr()) {
    return DiskResult::Err(makeError(SdkManifestErrorCode::ShaderManifestInvalid,
                                     "failed to load shader manifest: " + manifest.shaderManifest));
  }
  const auto& sm = shaders.value();
  for (const auto& entry : sm.entries) {
    const std::filesystem::path files[] = {
        sm.rootDirectory / entry.vertexSpirv,
        sm.rootDirectory / entry.vertexReflection,
        sm.rootDirectory / entry.fragmentSpirv,
        sm.rootDirectory / entry.fragmentReflection,
    };
    for (const auto& f : files) {
      if (!std::filesystem::is_regular_file(f, ec)) {
        return DiskResult::Err(makeError(SdkManifestErrorCode::MissingFile,
                                         "missing staged shader artifact: " + f.generic_string()));
      }
    }
  }
  return DiskResult::Ok(sm.entries.size());
}

}  // namespace atlantis::tools::project_model
