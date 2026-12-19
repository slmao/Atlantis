#include <atlantis/tools/project_cli/project_cli.h>

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_catalog_source.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/guid_mint.h>
#include <atlantis/shader_system/shader_manifest.h>
#include <atlantis/tools/project_model/project_diagnostics.h>

#include "process_util.h"

#include <algorithm>
#include <cctype>
#include <charconv>
#include <chrono>
#include <fstream>
#include <iostream>
#include <set>
#include <sstream>

namespace atlantis::tools::project_cli {

namespace {

namespace fs = std::filesystem;
namespace pm = atlantis::tools::project_model;
namespace as = atlantis::asset_system;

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

[[nodiscard]] std::string readFileText(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  if (!in) return {};
  std::ostringstream ss;
  ss << in.rdbuf();
  return ss.str();
}

[[nodiscard]] bool writeFileText(const fs::path& path, std::string_view content) {
  std::ofstream out(path, std::ios::binary | std::ios::trunc);
  if (!out) return false;
  out.write(content.data(), static_cast<std::streamsize>(content.size()));
  return static_cast<bool>(out);
}

[[nodiscard]] std::string replaceAll(std::string text, std::string_view from, std::string_view to) {
  if (from.empty()) return text;
  std::size_t pos = 0;
  while ((pos = text.find(from, pos)) != std::string::npos) {
    text.replace(pos, from.size(), to);
    pos += to.size();
  }
  return text;
}

[[nodiscard]] bool parsePositiveInt(std::string_view token, int& out, int minVal) {
  int val = 0;
  const auto [ptr, ec] = std::from_chars(token.data(), token.data() + token.size(), val);
  if (ec != std::errc{} || ptr != token.data() + token.size() || val < minVal) return false;
  out = val;
  return true;
}

[[nodiscard]] bool parseUInt16(std::string_view token, std::uint16_t& out) {
  std::uint16_t val = 0;
  const auto [ptr, ec] = std::from_chars(token.data(), token.data() + token.size(), val);
  if (ec != std::errc{} || ptr != token.data() + token.size()) return false;
  out = val;
  return true;
}

// Resolves SDK root in Spec 0206 R1 order: --sdk > ATLANTIS_SDK_ROOT > sibling <exe_dir>/../sdk_manifest.json.
[[nodiscard]] atlantis::Result<fs::path, std::string> resolveSdkRoot(const ParsedCommand& command,
                                                                     const fs::path& executablePath) {
  using R = atlantis::Result<fs::path, std::string>;
  std::error_code ec;
  if (command.sdkDir.has_value()) {
    fs::path p = fs::weakly_canonical(*command.sdkDir, ec);
    if (ec) p = *command.sdkDir;
    if (!fs::is_regular_file(p / "sdk_manifest.json", ec)) {
      return R::Err("--sdk directory does not contain sdk_manifest.json: " + p.generic_string());
    }
    return R::Ok(std::move(p));
  }
  if (const auto envSdk = detail::getEnvVar("ATLANTIS_SDK_ROOT")) {
    fs::path p = fs::weakly_canonical(fs::path(*envSdk), ec);
    if (ec) p = fs::path(*envSdk);
    if (fs::is_regular_file(p / "sdk_manifest.json", ec)) return R::Ok(std::move(p));
    return R::Err("ATLANTIS_SDK_ROOT does not contain sdk_manifest.json: " + p.generic_string());
  }
  if (!executablePath.empty()) {
    fs::path sibling = executablePath.parent_path().parent_path();
    if (fs::is_regular_file(sibling / "sdk_manifest.json", ec)) {
      fs::path canonical = fs::weakly_canonical(sibling, ec);
      return R::Ok(ec ? std::move(sibling) : std::move(canonical));
    }
  }
  return R::Err("unable to locate Atlantis SDK (pass --sdk <dir>, set ATLANTIS_SDK_ROOT, or run from <sdk>/bin/)");
}

struct LoadedContext {
  fs::path sdkRoot;
  pm::SdkManifest sdk;
  fs::path projectRoot;
  pm::ProjectManifest project;
};

[[nodiscard]] atlantis::Result<LoadedContext, std::string> loadSdkAndProject(const ParsedCommand& command,
                                                                             const fs::path& executablePath) {
  using R = atlantis::Result<LoadedContext, std::string>;
  auto sdkRootRes = resolveSdkRoot(command, executablePath);
  if (sdkRootRes.isErr()) return R::Err(sdkRootRes.error());
  const fs::path sdkRoot = sdkRootRes.value();

  auto sdkManifest = pm::loadSdkManifest(sdkRoot / "sdk_manifest.json");
  if (sdkManifest.isErr()) return R::Err("invalid SDK manifest: " + sdkManifest.error().message);
  auto sdkDisk = pm::validateSdkOnDisk(sdkRoot, sdkManifest.value());
  if (sdkDisk.isErr()) return R::Err("incomplete SDK installation: " + sdkDisk.error().message);

  std::error_code ec;
  fs::path projectRoot = fs::weakly_canonical(command.projectDir, ec);
  if (ec) projectRoot = command.projectDir;
  auto projManifest = pm::loadProjectManifest(projectRoot / "atlantis.project.json");
  if (projManifest.isErr()) return R::Err("invalid project manifest: " + projManifest.error().message);
  auto projDisk = pm::validateProjectOnDisk(projectRoot, projManifest.value(), &sdkManifest.value());
  if (projDisk.isErr()) return R::Err("project validation failed: " + projDisk.error().message);

  return R::Ok(LoadedContext{sdkRoot, std::move(sdkManifest.value()), projectRoot, std::move(projManifest.value())});
}

[[nodiscard]] std::string slugFromPath(std::string_view logicalPath) {
  const std::size_t slash = logicalPath.find('/');
  if (slash != std::string_view::npos && slash > 0) return std::string(logicalPath.substr(0, slash));
  std::string stem = fs::path(std::string(logicalPath)).stem().generic_string();
  return stem.empty() ? std::string("import") : stem;
}

[[nodiscard]] std::string sanitizeSlug(std::string_view raw) {
  std::string out;
  out.reserve(raw.size());
  for (char c : raw) {
    const unsigned char u = static_cast<unsigned char>(c);
    if ((u >= 'a' && u <= 'z') || (u >= 'A' && u <= 'Z') || (u >= '0' && u <= '9') || c == '_' || c == '-') {
      out.push_back(static_cast<char>(std::tolower(u)));
    } else if (c == ' ' || c == '.') {
      out.push_back('_');
    }
  }
  return out;
}

// Extracts non-data external relative "uri" values from a glTF JSON document.
[[nodiscard]] atlantis::Result<std::vector<std::string>, std::string> extractGltfExternalUris(std::string_view gltfText) {
  using R = atlantis::Result<std::vector<std::string>, std::string>;
  std::vector<std::string> uris;
  std::set<std::string> seen;
  std::size_t pos = 0;
  while ((pos = gltfText.find("\"uri\"", pos)) != std::string_view::npos) {
    pos += 5;
    while (pos < gltfText.size() && std::isspace(static_cast<unsigned char>(gltfText[pos]))) ++pos;
    if (pos >= gltfText.size() || gltfText[pos] != ':') continue;
    ++pos;
    while (pos < gltfText.size() && std::isspace(static_cast<unsigned char>(gltfText[pos]))) ++pos;
    if (pos >= gltfText.size() || gltfText[pos] != '"') continue;
    ++pos;
    std::string uri;
    while (pos < gltfText.size() && gltfText[pos] != '"') {
      if (gltfText[pos] == '\\' && pos + 1 < gltfText.size()) {
        ++pos;
      }
      uri.push_back(gltfText[pos++]);
    }
    if (uri.empty() || uri.starts_with("data:")) continue;
    if (!pm::isSafeRelativePath(uri)) {
      return R::Err("unsafe external URI in glTF (must be relative without '..'): " + uri);
    }
    if (seen.insert(uri).second) uris.push_back(std::move(uri));
  }
  return R::Ok(std::move(uris));
}

[[nodiscard]] atlantis::Result<std::size_t, std::string> cookProjectAssets(const LoadedContext& ctx,
                                                                           const fs::path& cookedOutDir,
                                                                           bool captureOutput,
                                                                           std::string& capturedLog) {
  using R = atlantis::Result<std::size_t, std::string>;
  auto planRes = buildCookPlan(ctx.projectRoot, ctx.project);
  if (planRes.isErr()) return R::Err(planRes.error());
  const auto& steps = planRes.value();

  std::error_code ec;
  fs::remove_all(cookedOutDir, ec);
  fs::create_directories(cookedOutDir, ec);
  if (ec) return R::Err("cannot create cooked output directory: " + cookedOutDir.generic_string());

  const fs::path cooker = ctx.sdkRoot / fs::path(ctx.sdk.tools.assetCooker);
  const fs::path importer = ctx.sdkRoot / fs::path(ctx.sdk.tools.gltfImporter);
  const fs::path assetsRoot = ctx.projectRoot / fs::path(ctx.project.assetsRoot);
  const fs::path contentParent = ctx.projectRoot / "content";
  const fs::path catalogSource = ctx.projectRoot / fs::path(ctx.project.catalogSource);
  const fs::path importsRoot = cookedOutDir / "imports";

  std::ostringstream decls;
  std::vector<std::string> importFragments;
  for (const CookStep& step : steps) {
    if (step.kind == "gltf_import") {
      const std::string slug = slugFromPath(step.logicalPath);
      const fs::path importDir = importsRoot / slug / "import";
      const fs::path importCookedDir = importsRoot / slug / "cooked";
      fs::create_directories(importDir, ec);
      fs::create_directories(importCookedDir, ec);

      const std::vector<std::string> importArgs = {
          "--input=" + step.sourcePath.generic_string(),
          "--output-dir=" + importDir.generic_string(),
          "--name=" + slug,
          "--content-root=" + step.sourcePath.parent_path().generic_string(),
          "--catalog-source=" + catalogSource.generic_string(),
      };
      const auto impProc = detail::runChildProcess(importer, importArgs, ctx.projectRoot, {}, captureOutput);
      capturedLog += impProc.output;
      if (!impProc.started) return R::Err(impProc.launchError);
      if (impProc.exitCode != 0) {
        return R::Err("atlantis_gltf_importer failed for " + step.logicalPath + " (exit " +
                      std::to_string(impProc.exitCode) + ")");
      }

      const std::vector<std::string> cookManifestArgs = {
          "--kind=cook-manifest",
          "--import-dir=" + importDir.generic_string(),
          "--cooked-dir=" + importCookedDir.generic_string(),
          "--content-parent=" + contentParent.generic_string(),
      };
      const auto cmProc = detail::runChildProcess(cooker, cookManifestArgs, ctx.projectRoot, {}, captureOutput);
      capturedLog += cmProc.output;
      if (!cmProc.started) return R::Err(cmProc.launchError);
      if (cmProc.exitCode != 0) {
        return R::Err("atlantis_asset_cooker cook-manifest failed for " + step.logicalPath + " (exit " +
                      std::to_string(cmProc.exitCode) + ")");
      }
      importFragments.push_back((importDir / "import.catalog.txt").generic_string());
    } else {
      std::vector<std::string> args = {
          "--kind=" + step.kind,
          "--source=" + step.sourcePath.generic_string(),
          "--asset-root=" + assetsRoot.generic_string(),
          "--output-dir=" + cookedOutDir.generic_string(),
          "--catalog-source=" + catalogSource.generic_string(),
      };
      const auto proc = detail::runChildProcess(cooker, args, ctx.projectRoot, {}, captureOutput);
      capturedLog += proc.output;
      if (!proc.started) return R::Err(proc.launchError);
      if (proc.exitCode != 0) {
        return R::Err("atlantis_asset_cooker failed for " + step.logicalPath + " (exit " +
                      std::to_string(proc.exitCode) + ")");
      }
    }
    decls << step.kind << '\t' << step.rootToken << '\t' << step.logicalPath << '\n';
  }

  std::vector<std::string> fragments = std::move(importFragments);
  const std::string importsPrefix = importsRoot.generic_string() + "/";
  for (const auto& entry : fs::recursive_directory_iterator(cookedOutDir, ec)) {
    if (!entry.is_regular_file(ec)) continue;
    const std::string full = entry.path().generic_string();
    if (full.starts_with(importsPrefix)) continue;
    const std::string name = entry.path().filename().generic_string();
    if (name.ends_with(".catalog.txt")) fragments.push_back(full);
  }
  std::sort(fragments.begin(), fragments.end());
  std::ostringstream fragList;
  for (const std::string& f : fragments) fragList << f << '\n';

  const fs::path declPath = cookedOutDir / "declarations.txt";
  const fs::path fragPath = cookedOutDir / "fragments.txt";
  const fs::path outCatalog = cookedOutDir / "asset_catalog.txt";
  if (!writeFileText(declPath, decls.str()) || !writeFileText(fragPath, fragList.str())) {
    return R::Err("failed to write cook assembly manifests under " + cookedOutDir.generic_string());
  }

  const std::vector<std::string> assembleArgs = {
      "--kind=assemble-catalog",
      "--catalog-source=" + catalogSource.generic_string(),
      "--declarations=" + declPath.generic_string(),
      "--fragment-list=" + fragPath.generic_string(),
      "--out=" + outCatalog.generic_string(),
  };
  const auto assemble = detail::runChildProcess(cooker, assembleArgs, ctx.projectRoot, {}, captureOutput);
  capturedLog += assemble.output;
  if (!assemble.started) return R::Err(assemble.launchError);
  if (assemble.exitCode != 0) {
    return R::Err("atlantis_asset_cooker assemble-catalog failed (exit " + std::to_string(assemble.exitCode) + ")");
  }
  return R::Ok(steps.size());
}

[[nodiscard]] atlantis::Result<std::monostate, std::string> buildManagedProject(const LoadedContext& ctx,
                                                                                std::string_view config,
                                                                                bool captureOutput,
                                                                                std::string& capturedLog) {
  using R = atlantis::Result<std::monostate, std::string>;
  const fs::path launcher = ctx.projectRoot / fs::path(ctx.project.gameplay.launcherProject);
  const std::vector<std::string> args = {"build", launcher.generic_string(), "-c", std::string(config), "--nologo"};
  const std::vector<std::pair<std::string, std::string>> env = {{"ATLANTIS_SDK_ROOT", ctx.sdkRoot.string()}};
  const auto proc = detail::runChildProcess("dotnet", args, ctx.projectRoot, env, captureOutput);
  capturedLog += proc.output;
  if (!proc.started) return R::Err(proc.launchError);
  if (proc.exitCode != 0) return R::Err("dotnet build failed (exit " + std::to_string(proc.exitCode) + ")");
  return R::Ok(std::monostate{});
}

[[nodiscard]] fs::path builtExecutablePath(const LoadedContext& ctx, std::string_view config) {
  const fs::path launcherDir = (ctx.projectRoot / fs::path(ctx.project.gameplay.launcherProject)).parent_path();
  return launcherDir / "bin" / std::string(config) / "net10.0" / (ctx.project.name + ".exe");
}

[[nodiscard]] fs::path findBuiltGameLogicDll(const fs::path& projectRoot,
                                             const pm::ProjectManifest& project,
                                             std::string_view config) {
  std::error_code ec;
  const fs::path logicProj = projectRoot / fs::path(project.gameplay.logicProject);
  const std::string dllName = project.gameplay.logicAssembly + ".dll";
  const fs::path direct = logicProj.parent_path() / "bin" / std::string(config) / "net10.0" / dllName;
  if (fs::is_regular_file(direct, ec)) return direct;
  const fs::path launcherDir = (projectRoot / fs::path(project.gameplay.launcherProject)).parent_path();
  const fs::path inLauncher = launcherDir / "bin" / std::string(config) / "net10.0" / dllName;
  if (fs::is_regular_file(inLauncher, ec)) return inLauncher;
  return {};
}

[[nodiscard]] fs::path findAnyBuiltGameLogicDll(const fs::path& projectRoot, const pm::ProjectManifest& project) {
  if (fs::path dbg = findBuiltGameLogicDll(projectRoot, project, "Debug"); !dbg.empty()) return dbg;
  return findBuiltGameLogicDll(projectRoot, project, "Release");
}

// Skips redundant dotnet build when only component JSON sidecars changed (Spec 0218 R5 / T12).
[[nodiscard]] bool isManagedProjectUpToDate(const LoadedContext& ctx, std::string_view config) {
  std::error_code ec;
  const fs::path exe = builtExecutablePath(ctx, config);
  const fs::path logicDll = findBuiltGameLogicDll(ctx.projectRoot, ctx.project, config);
  if (!fs::is_regular_file(exe, ec) || !fs::is_regular_file(logicDll, ec)) return false;

  const auto exeTime = fs::last_write_time(exe, ec);
  if (ec) return false;
  const auto dllTime = fs::last_write_time(logicDll, ec);
  if (ec) return false;
  const auto oldestOut = (exeTime < dllTime) ? exeTime : dllTime;

  const auto isNewer = [&](const fs::path& p) -> bool {
    std::error_code tec;
    if (!fs::is_regular_file(p, tec)) return false;
    const auto t = fs::last_write_time(p, tec);
    return !tec && t > oldestOut;
  };

  if (isNewer(ctx.projectRoot / "atlantis.project.json")) return false;
  if (isNewer(ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Engine.dll")) return false;
  if (isNewer(ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Engine.Generators.dll")) return false;

  const fs::path srcDir = ctx.projectRoot / "src";
  if (fs::is_directory(srcDir, ec)) {
    for (fs::recursive_directory_iterator it(srcDir, ec), end; it != end && !ec; it.increment(ec)) {
      if (it->is_directory(ec)) {
        const std::string name = it->path().filename().generic_string();
        if (name == "bin" || name == "obj") it.disable_recursion_pending();
        continue;
      }
      const std::string ext = it->path().extension().generic_string();
      if ((ext == ".cs" || ext == ".csproj" || ext == ".props") && isNewer(it->path())) return false;
    }
  }
  return true;
}

[[nodiscard]] std::string extractJsonArrayField(std::string_view jsonText, std::string_view key) {
  const std::string needle = "\"" + std::string(key) + "\":[";
  const std::size_t pos = jsonText.find(needle);
  if (pos == std::string_view::npos) return "[]";
  const std::size_t start = pos + needle.size() - 1;
  int depth = 0;
  bool inStr = false;
  bool escape = false;
  for (std::size_t i = start; i < jsonText.size(); ++i) {
    const char c = jsonText[i];
    if (escape) {
      escape = false;
      continue;
    }
    if (inStr) {
      if (c == '\\') escape = true;
      else if (c == '"') inStr = false;
      continue;
    }
    if (c == '"') inStr = true;
    else if (c == '[') ++depth;
    else if (c == ']') {
      if (--depth == 0) return std::string(jsonText.substr(start, i - start + 1));
    }
  }
  return "[]";
}

struct ComponentCliResult {
  bool ok = true;
  std::string diagnosticsArray = "[]";
  std::string impactsArray = "[]";
  std::string rawOutput;
};

[[nodiscard]] atlantis::Result<ComponentCliResult, std::string> runComponentsCliValidate(
    const fs::path& sdkRoot,
    const pm::SdkManifest& sdk,
    const fs::path& projectRoot,
    const pm::ProjectManifest& project,
    const std::optional<fs::path>& cookedCatalog,
    const fs::path& schemaAssembly,
    const std::optional<fs::path>& stageRoot,
    const std::optional<fs::path>& manifestOut,
    const std::optional<std::string>& impactQuery) {
  using R = atlantis::Result<ComponentCliResult, std::string>;
  if (!sdk.tools.componentsTool.has_value()) {
    return R::Ok(ComponentCliResult{});
  }
  const fs::path toolDll = sdkRoot / fs::path(*sdk.tools.componentsTool);
  std::error_code ec;
  if (!fs::is_regular_file(toolDll, ec)) {
    return R::Err("SDK componentsTool not found: " + toolDll.generic_string());
  }

  auto sceneIndices = pm::collectProjectSceneEntityIndices(projectRoot, project, cookedCatalog);
  if (sceneIndices.isErr()) return R::Err("scene index error: " + sceneIndices.error());

  const auto stamp = std::chrono::steady_clock::now().time_since_epoch().count();
  const fs::path idxFile = fs::temp_directory_path(ec) / ("atlantis_scene_index_" + std::to_string(stamp) + ".json");
  if (!writeFileText(idxFile, pm::serializeSceneEntityIndexJson(sceneIndices.value()))) {
    return R::Err("failed to write temporary scene index: " + idxFile.generic_string());
  }

  std::vector<std::string> args = {
      toolDll.generic_string(),
      "validate",
      "--project-root", projectRoot.generic_string(),
      "--scene-index", idxFile.generic_string(),
      "--json",
  };
  if (!schemaAssembly.empty()) {
    args.push_back("--schema-assembly");
    args.push_back(schemaAssembly.generic_string());
  }
  if (stageRoot.has_value()) {
    args.push_back("--stage-root");
    args.push_back(stageRoot->generic_string());
  }
  if (manifestOut.has_value()) {
    args.push_back("--manifest-out");
    args.push_back(manifestOut->generic_string());
  }
  if (impactQuery.has_value()) {
    args.push_back("--impact");
    args.push_back(*impactQuery);
  }

  const auto proc = detail::runChildProcess("dotnet", args, projectRoot, {}, true);
  fs::remove(idxFile, ec);
  if (!proc.started) return R::Err("failed to launch Atlantis.ComponentsCli: " + proc.launchError);

  ComponentCliResult res;
  res.ok = (proc.exitCode == 0);
  res.rawOutput = proc.output;
  res.diagnosticsArray = extractJsonArrayField(proc.output, "diagnostics");
  res.impactsArray = extractJsonArrayField(proc.output, "impacts");
  return R::Ok(std::move(res));
}

[[nodiscard]] bool hasProjectComponentSidecars(const fs::path& projectRoot) {
  std::error_code ec;
  const fs::path dir = projectRoot / "gameplay" / "scenes";
  if (!fs::is_directory(dir, ec)) return false;
  for (const auto& entry : fs::directory_iterator(dir, ec)) {
    if (entry.is_regular_file(ec)) return true;
  }
  return false;
}

[[nodiscard]] bool hasValidationOrRuntimeError(std::string_view output) noexcept {
  return output.find("[ERROR]") != std::string_view::npos ||
         output.find("Validation Error") != std::string_view::npos ||
         output.find("VUID-") != std::string_view::npos;
}

[[nodiscard]] atlantis::Result<std::monostate, std::string> copySdkShadersToPackage(const LoadedContext& ctx,
                                                                                    const fs::path& dstShadersDir) {
  using R = atlantis::Result<std::monostate, std::string>;
  const fs::path srcManifest = ctx.sdkRoot / fs::path(ctx.sdk.shaderManifest);
  auto loaded = atlantis::shader_system::loadShaderManifest(srcManifest);
  if (loaded.isErr()) return R::Err("failed to read SDK shader_manifest.json");

  std::error_code ec;
  fs::create_directories(dstShadersDir, ec);
  fs::copy_file(srcManifest, dstShadersDir / "shader_manifest.json", fs::copy_options::overwrite_existing, ec);
  if (ec) return R::Err("failed to copy shader_manifest.json to package");

  std::set<std::string> copied;
  const auto copyOne = [&](const fs::path& rel) -> bool {
    const std::string key = rel.generic_string();
    if (!copied.insert(key).second) return true;
    const fs::path src = loaded.value().rootDirectory / rel;
    const fs::path dst = dstShadersDir / rel;
    fs::create_directories(dst.parent_path(), ec);
    fs::copy_file(src, dst, fs::copy_options::overwrite_existing, ec);
    return !ec;
  };
  for (const auto& entry : loaded.value().entries) {
    if (!copyOne(entry.vertexSpirv) || !copyOne(entry.vertexReflection) || !copyOne(entry.fragmentSpirv) ||
        !copyOne(entry.fragmentReflection)) {
      return R::Err("failed to copy staged shader artifact into package");
    }
  }
  return R::Ok(std::monostate{});
}

}  // namespace

bool isValidProjectName(std::string_view name) noexcept {
  if (name.empty() || name.size() > 64) return false;
  const auto isAlpha = [](unsigned char c) { return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'); };
  const auto isAlnumUnder = [&](unsigned char c) { return isAlpha(c) || (c >= '0' && c <= '9') || c == '_'; };
  if (!isAlpha(static_cast<unsigned char>(name.front()))) return false;
  for (char c : name) {
    if (!isAlnumUnder(static_cast<unsigned char>(c))) return false;
  }
  return true;
}

bool isValidTemplateName(std::string_view name) noexcept {
  if (name.empty() || name.size() > 64) return false;
  for (char c : name) {
    const unsigned char u = static_cast<unsigned char>(c);
    const bool ok = (u >= 'a' && u <= 'z') || (u >= 'A' && u <= 'Z') || (u >= '0' && u <= '9') || c == '_' || c == '-';
    if (!ok) return false;
  }
  return true;
}

std::string usageText() {
  return "usage: atlantis_project <command> [options]\n"
         "commands:\n"
         "  create <name> --out <dir> [--template blank_csharp] [--sdk <dir>]\n"
         "  build [--project <dir>] [--config Debug|Release] [--sdk <dir>]\n"
         "  run [--project <dir>] [--config Debug|Release] [--sdk <dir>]\n"
         "      [--max-frames <n>] [--remote-port <p>] [--session-file <path>]\n"
         "      [--record-replay <path> | --replay <path>] [--timing-json <path>]\n"
         "      [--save-dir <dir>] [--no-validation] [--skip-build]\n"
         "  test [--project <dir>] [--config Debug|Release] [--sdk <dir>]\n"
         "       [--frames <n> | --replay <path>] [--timing-json <path>] [--save-dir <dir>]\n"
         "       [--no-validation] [--json]\n"
         "  publish [--project <dir>] [--out <dir>] [--config Release|Debug] [--sdk <dir>] [--self-contained]\n"
         "  import-gltf <file.gltf> [--project <dir>] [--name <slug>] [--reimport] [--sdk <dir>] [--json]\n"
         "  check [--project <dir>] [--impact <guid-or-path>] [--json]\n";
}

atlantis::Result<ParsedCommand, std::string> parseProjectCliArgs(std::span<const std::string_view> args) {
  using R = atlantis::Result<ParsedCommand, std::string>;
  if (args.empty() || args[0] == "--help" || args[0] == "-h" || args[0] == "help") {
    return R::Ok(ParsedCommand{CommandKind::Help});
  }

  ParsedCommand cmd;
  std::size_t idx = 1;
  if (args[0] == "create") {
    cmd.kind = CommandKind::Create;
    if (args.size() < 2 || args[1].starts_with("--")) return R::Err("create requires <name>");
    cmd.name = std::string(args[1]);
    if (!isValidProjectName(cmd.name)) {
      return R::Err("invalid project name (expected [A-Za-z][A-Za-z0-9_]{0,63}): " + cmd.name);
    }
    idx = 2;
  } else if (args[0] == "build") {
    cmd.kind = CommandKind::Build;
    cmd.config = "Debug";
  } else if (args[0] == "run") {
    cmd.kind = CommandKind::Run;
    cmd.config = "Debug";
  } else if (args[0] == "test") {
    cmd.kind = CommandKind::Test;
    cmd.config = "Debug";
  } else if (args[0] == "publish") {
    cmd.kind = CommandKind::Publish;
    cmd.config = "Release";
  } else if (args[0] == "import-gltf") {
    cmd.kind = CommandKind::ImportGltf;
    if (args.size() < 2 || args[1].starts_with("--")) return R::Err("import-gltf requires <file.gltf>");
    cmd.sourcePath = fs::path(std::string(args[1]));
    idx = 2;
  } else if (args[0] == "check") {
    cmd.kind = CommandKind::Check;
  } else {
    return R::Err("unknown command: " + std::string(args[0]));
  }

  const auto needValue = [&](std::size_t& i, std::string_view flag) -> atlantis::Result<std::string_view, std::string> {
    if (i + 1 >= args.size() || args[i + 1].empty()) {
      return atlantis::Result<std::string_view, std::string>::Err(std::string(flag) + " requires a value");
    }
    return atlantis::Result<std::string_view, std::string>::Ok(args[++i]);
  };

  for (; idx < args.size(); ++idx) {
    const std::string_view a = args[idx];
    if (a == "--help" || a == "-h") {
      cmd.kind = CommandKind::Help;
      return R::Ok(cmd);
    } else if (a == "--sdk") {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.sdkDir = fs::path(std::string(v.value()));
    } else if (a == "--out" && (cmd.kind == CommandKind::Create || cmd.kind == CommandKind::Publish)) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.outputDir = fs::path(std::string(v.value()));
    } else if (a == "--template" && cmd.kind == CommandKind::Create) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      if (!isValidTemplateName(v.value())) return R::Err("invalid --template name: " + std::string(v.value()));
      cmd.templateName = std::string(v.value());
    } else if (a == "--project" && cmd.kind != CommandKind::Create) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.projectDir = fs::path(std::string(v.value()));
    } else if (a == "--config" && cmd.kind != CommandKind::Create) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      if (v.value() != "Debug" && v.value() != "Release") {
        return R::Err("--config must be Debug or Release");
      }
      cmd.config = std::string(v.value());
    } else if (a == "--max-frames" && cmd.kind == CommandKind::Run) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      int n = 0;
      if (!parsePositiveInt(v.value(), n, 0)) return R::Err("--max-frames must be a non-negative integer");
      cmd.maxFrames = n;
    } else if (a == "--frames" && cmd.kind == CommandKind::Test) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      int n = 0;
      if (!parsePositiveInt(v.value(), n, 1)) return R::Err("--frames must be an integer >= 1");
      cmd.maxFrames = n;
    } else if (a == "--remote-port" && cmd.kind == CommandKind::Run) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      std::uint16_t port = 0;
      if (!parseUInt16(v.value(), port)) return R::Err("--remote-port must be 0..65535");
      cmd.remotePort = port;
    } else if (a == "--session-file" && cmd.kind == CommandKind::Run) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.sessionFile = fs::path(std::string(v.value()));
    } else if (a == "--replay" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.replayPath = fs::path(std::string(v.value()));
    } else if (a == "--record-replay" && cmd.kind == CommandKind::Run) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.recordReplayPath = fs::path(std::string(v.value()));
    } else if (a == "--timing-json" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.timingJsonPath = fs::path(std::string(v.value()));
    } else if (a == "--save-dir" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.saveDir = fs::path(std::string(v.value()));
    } else if (a == "--no-validation" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      cmd.noValidation = true;
    } else if (a == "--skip-build" && cmd.kind == CommandKind::Run) {
      cmd.skipBuild = true;
    } else if (a == "--json" &&
               (cmd.kind == CommandKind::Test || cmd.kind == CommandKind::ImportGltf || cmd.kind == CommandKind::Check)) {
      cmd.json = true;
    } else if (a == "--name" && cmd.kind == CommandKind::ImportGltf) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      if (!isValidTemplateName(v.value())) return R::Err("invalid --name slug: " + std::string(v.value()));
      cmd.name = std::string(v.value());
    } else if (a == "--reimport" && cmd.kind == CommandKind::ImportGltf) {
      cmd.reimport = true;
    } else if (a == "--impact" && cmd.kind == CommandKind::Check) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.impactQuery = std::string(v.value());
    } else if (a == "--self-contained" && cmd.kind == CommandKind::Publish) {
      cmd.selfContained = true;
    } else {
      return R::Err("unknown or invalid option for command: " + std::string(a));
    }
  }

  if (cmd.replayPath.has_value() && cmd.recordReplayPath.has_value()) {
    return R::Err("--replay and --record-replay are mutually exclusive");
  }
  if (cmd.kind == CommandKind::Test && !cmd.maxFrames.has_value() && !cmd.replayPath.has_value()) {
    cmd.maxFrames = 5;
  }
  if (cmd.kind == CommandKind::Create && cmd.outputDir.empty()) {
    return R::Err("create requires --out <dir>");
  }
  return R::Ok(std::move(cmd));
}

atlantis::Result<std::vector<CookStep>, std::string> buildCookPlan(const fs::path& projectRoot,
                                                                   const pm::ProjectManifest& manifest) {
  using R = atlantis::Result<std::vector<CookStep>, std::string>;
  const fs::path catalogPath = projectRoot / fs::path(manifest.catalogSource);
  const std::string text = readFileText(catalogPath);
  if (text.empty()) return R::Err("cannot read catalog source: " + catalogPath.generic_string());

  auto parsed = as::parseAssetCatalogSource(text);
  if (parsed.isErr()) return R::Err("invalid asset_catalog.txt: " + catalogPath.generic_string());

  const fs::path assetsRoot = projectRoot / fs::path(manifest.assetsRoot);
  const fs::path contentRoot = projectRoot / "content";
  std::vector<CookStep> steps;
  steps.reserve(parsed.value().entries().size());
  for (const as::CatalogSourceEntry& entry : parsed.value().entries()) {
    const fs::path source =
        (entry.root == as::CatalogRoot::Content ? contentRoot : assetsRoot) / fs::path(entry.path);
    std::error_code ec;
    if (!fs::is_regular_file(source, ec)) {
      return R::Err("declared asset source file missing: " + source.generic_string());
    }
    steps.push_back(CookStep{std::string(as::toString(entry.type)), std::string(as::toString(entry.root)), entry.path,
                             source});
  }
  return R::Ok(std::move(steps));
}

atlantis::Result<fs::path, std::string> scaffoldProjectFromTemplate(const fs::path& templateDir,
                                                                    const fs::path& outputDir,
                                                                    std::string_view projectName,
                                                                    const pm::SemVer& engineVersion,
                                                                    const pm::SdkManifest* sdk) {
  using R = atlantis::Result<fs::path, std::string>;
  if (!isValidProjectName(projectName)) return R::Err("invalid project name: " + std::string(projectName));

  std::error_code ec;
  if (!fs::is_directory(templateDir, ec)) {
    return R::Err("template directory not found: " + templateDir.generic_string());
  }
  if (fs::exists(outputDir, ec)) {
    if (!fs::is_directory(outputDir, ec)) return R::Err("output path exists and is not a directory");
    if (!fs::is_empty(outputDir, ec)) return R::Err("output directory must be empty: " + outputDir.generic_string());
  } else {
    fs::create_directories(outputDir, ec);
    if (ec) return R::Err("failed to create output directory: " + outputDir.generic_string());
  }

  fs::copy(templateDir, outputDir, fs::copy_options::recursive, ec);
  if (ec) return R::Err("failed to copy template files: " + ec.message());

  const std::string versionText = pm::toString(engineVersion);
  for (const auto& entry : fs::recursive_directory_iterator(outputDir, ec)) {
    if (!entry.is_regular_file(ec)) continue;
    const std::string ext = entry.path().extension().generic_string();
    const std::string name = entry.path().filename().generic_string();
    if (ext != ".cs" && ext != ".csproj" && name != "atlantis.project.json") continue;

    std::string text = readFileText(entry.path());
    text = replaceAll(std::move(text), "BlankProject", projectName);
    if (name == "atlantis.project.json") {
      // Stamp engineVersion to the active SDK's version.
      const std::string needle = "\"engineVersion\": \"";
      const std::size_t pos = text.find(needle);
      if (pos != std::string::npos) {
        const std::size_t valStart = pos + needle.size();
        const std::size_t valEnd = text.find('"', valStart);
        if (valEnd != std::string::npos) text.replace(valStart, valEnd - valStart, versionText);
      }
    }
    if (!writeFileText(entry.path(), text)) {
      return R::Err("failed to rewrite scaffolded file: " + entry.path().generic_string());
    }
  }

  auto loaded = pm::loadProjectManifest(outputDir / "atlantis.project.json");
  if (loaded.isErr()) return R::Err("scaffolded project manifest invalid: " + loaded.error().message);
  auto validated = pm::validateProjectOnDisk(outputDir, loaded.value(), sdk);
  if (validated.isErr()) return R::Err("scaffolded project validation failed: " + validated.error().message);
  return R::Ok(outputDir);
}

int runProjectCli(const ParsedCommand& command, const fs::path& executablePath, std::ostream& out, std::ostream& err) {
  if (command.kind == CommandKind::Help) {
    out << usageText();
    return kExitOk;
  }

  if (command.kind == CommandKind::Create) {
    auto sdkRootRes = resolveSdkRoot(command, executablePath);
    if (sdkRootRes.isErr()) {
      err << "atlantis_project: " << sdkRootRes.error() << '\n';
      return kExitUsageOrConfigError;
    }
    const fs::path sdkRoot = sdkRootRes.value();
    auto sdkManifest = pm::loadSdkManifest(sdkRoot / "sdk_manifest.json");
    if (sdkManifest.isErr()) {
      err << "atlantis_project: invalid SDK manifest: " << sdkManifest.error().message << '\n';
      return kExitUsageOrConfigError;
    }
    auto sdkDisk = pm::validateSdkOnDisk(sdkRoot, sdkManifest.value());
    if (sdkDisk.isErr()) {
      err << "atlantis_project: incomplete SDK: " << sdkDisk.error().message << '\n';
      return kExitUsageOrConfigError;
    }
    const fs::path templateDir = sdkRoot / "templates" / command.templateName;
    auto created = scaffoldProjectFromTemplate(templateDir, command.outputDir, command.name,
                                               sdkManifest.value().engineVersion, &sdkManifest.value());
    if (created.isErr()) {
      err << "atlantis_project: create failed: " << created.error() << '\n';
      return kExitUsageOrConfigError;
    }
    out << "Created project '" << command.name << "' at " << created.value().generic_string() << " (engine "
        << pm::toString(sdkManifest.value().engineVersion) << ")\n";
    return kExitOk;
  }

  if (command.kind == CommandKind::Check) {
    std::error_code ec;
    fs::path projectRoot = fs::weakly_canonical(command.projectDir, ec);
    if (ec) projectRoot = command.projectDir;
    auto projManifest = pm::loadProjectManifest(projectRoot / "atlantis.project.json");
    if (projManifest.isErr()) {
      err << "atlantis_project: invalid project manifest: " << projManifest.error().message << '\n';
      return kExitUsageOrConfigError;
    }
    auto reportRes = pm::analyzeProjectReferences(projectRoot, projManifest.value());
    if (reportRes.isErr()) {
      err << "atlantis_project: check failed: " << reportRes.error() << '\n';
      return kExitUsageOrConfigError;
    }
    const pm::ProjectReferenceReport& report = reportRes.value();
    std::vector<pm::AssetReferenceUsage> impactMatches;
    const std::vector<pm::AssetReferenceUsage>* impactPtr = nullptr;
    std::optional<std::string_view> impactView;
    if (command.impactQuery.has_value()) {
      impactMatches = pm::queryDeletionImpact(report, *command.impactQuery);
      impactPtr = &impactMatches;
      impactView = *command.impactQuery;
    }

    // Validate optional gameplay/scenes/*.components.json sidecars via shared managed validator (Spec 0218 R2).
    bool componentsHealthy = true;
    std::optional<std::string> compDiagArr;
    std::optional<std::string> compImpactArr;
    std::string compRawOutput;
    const bool hasSidecars = hasProjectComponentSidecars(projectRoot);
    auto sdkRootOpt = resolveSdkRoot(command, executablePath);
    if (sdkRootOpt.isOk()) {
      auto sdkMan = pm::loadSdkManifest(sdkRootOpt.value() / "sdk_manifest.json");
      if (sdkMan.isOk() && sdkMan.value().tools.componentsTool.has_value()) {
        const fs::path logicDll = findAnyBuiltGameLogicDll(projectRoot, projManifest.value());
        auto compRes = runComponentsCliValidate(sdkRootOpt.value(), sdkMan.value(), projectRoot, projManifest.value(),
                                                std::nullopt, logicDll, std::nullopt, std::nullopt, command.impactQuery);
        if (compRes.isErr()) {
          err << "atlantis_project: component check failed: " << compRes.error() << '\n';
          return kExitCommandFailed;
        }
        componentsHealthy = compRes.value().ok;
        compDiagArr = compRes.value().diagnosticsArray;
        compImpactArr = compRes.value().impactsArray;
        compRawOutput = compRes.value().rawOutput;
      } else if (hasSidecars) {
        err << "atlantis_project: SDK componentsTool unavailable for gameplay/scenes validation\n";
        return kExitCommandFailed;
      }
    } else if (hasSidecars) {
      err << "atlantis_project: gameplay/scenes sidecars found, but SDK could not be resolved (" << sdkRootOpt.error()
          << ")\n";
      return kExitCommandFailed;
    }

    const bool overallHealthy = report.healthy() && componentsHealthy;
    if (command.json) {
      out << pm::serializeDiagnosticsJson(
          report, impactView, impactPtr, componentsHealthy,
          compDiagArr.has_value() ? std::optional<std::string_view>(*compDiagArr) : std::nullopt,
          compImpactArr.has_value() ? std::optional<std::string_view>(*compImpactArr) : std::nullopt);
    } else {
      if (overallHealthy) {
        out << "[OK] '" << report.projectName << "': 0 missing sources, 0 broken references ("
            << report.usages.size() << " reference(s) verified)\n";
      } else {
        for (const pm::MissingSourceEntry& m : report.missingSources) {
          out << "[ERROR] missing-source: " << m.root << ":" << m.logicalPath << " (" << as::toString(m.guid)
              << ") missing at " << m.expectedFile << '\n';
        }
        for (const pm::BrokenReferenceEntry& b : report.brokenReferences) {
          out << "[ERROR] broken-ref (" << pm::toString(b.reason) << "): " << b.ownerPath;
          if (b.nodeId != 0) out << " node_id=" << b.nodeId << " guid=" << b.nodeGuid;
          out << " field=" << b.field << " target=" << as::toString(b.targetGuid) << " -- " << b.detail << '\n';
        }
        if (!componentsHealthy) {
          out << "[ERROR] component-diagnostics: " << (compDiagArr.has_value() ? *compDiagArr : compRawOutput) << '\n';
        }
      }
      if (command.impactQuery.has_value()) {
        out << "Impact for '" << *command.impactQuery << "': " << impactMatches.size() << " asset reference(s)\n";
        for (const pm::AssetReferenceUsage& u : impactMatches) {
          out << "  - " << u.ownerPath;
          if (u.nodeId != 0) out << " node_id=" << u.nodeId << " guid=" << u.nodeGuid;
          out << " field=" << u.field << " target=" << as::toString(u.targetGuid) << '\n';
        }
        if (compImpactArr.has_value() && *compImpactArr != "[]") {
          out << "Component impacts: " << *compImpactArr << '\n';
        }
      }
    }
    return overallHealthy ? kExitOk : kExitCommandFailed;
  }

  auto ctxRes = loadSdkAndProject(command, executablePath);
  if (ctxRes.isErr()) {
    err << "atlantis_project: " << ctxRes.error() << '\n';
    return kExitUsageOrConfigError;
  }
  const LoadedContext& ctx = ctxRes.value();

  if (command.kind == CommandKind::ImportGltf) {
    std::error_code ec;
    fs::path srcGltf = fs::weakly_canonical(command.sourcePath, ec);
    if (ec) srcGltf = command.sourcePath;
    if (!fs::is_regular_file(srcGltf, ec)) {
      err << "atlantis_project: glTF source file not found: " << srcGltf.generic_string() << '\n';
      return kExitUsageOrConfigError;
    }
    const std::string gltfText = readFileText(srcGltf);
    if (gltfText.empty()) {
      err << "atlantis_project: glTF source file is unreadable or empty: " << srcGltf.generic_string() << '\n';
      return kExitUsageOrConfigError;
    }
    auto urisRes = extractGltfExternalUris(gltfText);
    if (urisRes.isErr()) {
      err << "atlantis_project: " << urisRes.error() << '\n';
      return kExitUsageOrConfigError;
    }
    const fs::path srcDir = srcGltf.parent_path();
    for (const std::string& uri : urisRes.value()) {
      if (!fs::is_regular_file(srcDir / fs::path(uri), ec)) {
        err << "atlantis_project: missing glTF companion file: " << (srcDir / fs::path(uri)).generic_string() << '\n';
        return kExitUsageOrConfigError;
      }
    }

    const std::string slug = command.name.empty() ? sanitizeSlug(srcGltf.stem().generic_string()) : command.name;
    if (!isValidTemplateName(slug)) {
      err << "atlantis_project: invalid import slug (pass --name <slug>): " << slug << '\n';
      return kExitUsageOrConfigError;
    }

    const fs::path catalogPath = ctx.projectRoot / fs::path(ctx.project.catalogSource);
    const std::string catText = readFileText(catalogPath);
    auto parsedCat = as::parseAssetCatalogSource(catText);
    if (parsedCat.isErr()) {
      err << "atlantis_project: invalid asset_catalog.txt: " << catalogPath.generic_string() << '\n';
      return kExitUsageOrConfigError;
    }

    std::vector<as::CatalogSourceEntry> entries = parsedCat.value().entries();
    const std::string slugPrefix = slug + "/";
    std::optional<std::size_t> existingIdx;
    for (std::size_t i = 0; i < entries.size(); ++i) {
      if (entries[i].root == as::CatalogRoot::Content && entries[i].type == as::CatalogAssetType::GltfImport &&
          entries[i].path.starts_with(slugPrefix)) {
        existingIdx = i;
        break;
      }
    }

    if (command.reimport && !existingIdx.has_value()) {
      err << "atlantis_project: --reimport requires an existing gltf_import entry for slug '" << slug << "'\n";
      return kExitUsageOrConfigError;
    }
    if (!command.reimport && existingIdx.has_value()) {
      err << "atlantis_project: gltf_import slug '" << slug << "' already exists (pass --reimport to update)\n";
      return kExitUsageOrConfigError;
    }

    const fs::path cookedDir = ctx.projectRoot / fs::path(ctx.project.cookedDir);
    const fs::path cookedCatalogPath = cookedDir / "asset_catalog.txt";
    std::set<std::string> prevChildGuids;
    if (existingIdx.has_value() && fs::is_regular_file(cookedCatalogPath, ec)) {
      const std::string prevCookedText = readFileText(cookedCatalogPath);
      if (auto prevRecords = as::parseAssetCatalogRecords(prevCookedText); prevRecords.isOk()) {
        for (const as::AssetCatalogRecord& rec : prevRecords.value()) {
          if (rec.source.root == as::CatalogRoot::Content && rec.source.path == entries[*existingIdx].path) {
            prevChildGuids.insert(as::toString(rec.guid));
          }
        }
      }
    }

    std::string logicalPath;
    as::AssetGuid rootGuid{};
    if (existingIdx.has_value()) {
      logicalPath = entries[*existingIdx].path;
      rootGuid = entries[*existingIdx].guid;
    } else {
      std::string fileName = srcGltf.filename().generic_string();
      logicalPath = slug + "/" + fileName;
      rootGuid = as::mintAssetGuids(1).front();
      entries.push_back(as::CatalogSourceEntry{rootGuid, as::CatalogAssetType::GltfImport, as::CatalogRoot::Content,
                                               logicalPath});
    }

    const fs::path dstGltf = ctx.projectRoot / "content" / fs::path(logicalPath);
    const fs::path dstDir = dstGltf.parent_path();
    const bool inPlace = fs::exists(dstDir, ec) && fs::equivalent(srcDir, dstDir, ec);
    if (inPlace) {
      if (!fs::equivalent(srcGltf, dstGltf, ec)) {
        fs::copy_file(srcGltf, dstGltf, fs::copy_options::overwrite_existing, ec);
        if (ec) {
          err << "atlantis_project: failed to copy glTF source: " << ec.message() << '\n';
          return kExitCommandFailed;
        }
      }
    } else {
      fs::remove_all(dstDir, ec);
      fs::create_directories(dstDir, ec);
      if (ec) {
        err << "atlantis_project: cannot create content directory: " << dstDir.generic_string() << '\n';
        return kExitCommandFailed;
      }
      fs::copy_file(srcGltf, dstGltf, fs::copy_options::overwrite_existing, ec);
      if (ec) {
        err << "atlantis_project: failed to copy glTF source: " << ec.message() << '\n';
        return kExitCommandFailed;
      }
      for (const std::string& uri : urisRes.value()) {
        const fs::path dstCompanion = dstDir / fs::path(uri);
        fs::create_directories(dstCompanion.parent_path(), ec);
        fs::copy_file(srcDir / fs::path(uri), dstCompanion, fs::copy_options::overwrite_existing, ec);
        if (ec) {
          err << "atlantis_project: failed to copy glTF companion file " << uri << ": " << ec.message() << '\n';
          return kExitCommandFailed;
        }
      }
    }

    if (!existingIdx.has_value()) {
      const std::string serialized = as::serializeAssetCatalogSource(entries);
      if (!writeFileText(catalogPath, serialized)) {
        err << "atlantis_project: failed to update asset_catalog.txt\n";
        return kExitCommandFailed;
      }
    }

    std::string cookLog;
    auto cooked = cookProjectAssets(ctx, cookedDir, command.json, cookLog);
    if (cooked.isErr()) {
      err << "atlantis_project: " << cooked.error() << '\n';
      if (!cookLog.empty()) err << cookLog;
      return kExitCommandFailed;
    }

    struct DerivedAsset {
      std::string guid;
      std::string type;
      std::string subKey;
    };
    std::vector<DerivedAsset> derived;
    std::set<std::string> newChildGuids;
    if (auto newRecords = as::parseAssetCatalogRecords(readFileText(cookedCatalogPath)); newRecords.isOk()) {
      for (const as::AssetCatalogRecord& rec : newRecords.value()) {
        if (rec.source.root == as::CatalogRoot::Content && rec.source.path == logicalPath) {
          const std::string g = as::toString(rec.guid);
          newChildGuids.insert(g);
          derived.push_back(DerivedAsset{g, std::string(as::toString(rec.type)), rec.source.subKey});
        }
      }
    }

    std::vector<std::string> keptGuids;
    std::vector<std::string> addedGuids;
    std::vector<std::string> removedGuids;
    for (const std::string& g : newChildGuids) {
      if (prevChildGuids.contains(g)) keptGuids.push_back(g);
      else addedGuids.push_back(g);
    }
    for (const std::string& g : prevChildGuids) {
      if (!newChildGuids.contains(g)) removedGuids.push_back(g);
    }

    if (command.json) {
      const auto emitGuidArray = [&](const std::vector<std::string>& list) {
        out << '[';
        for (std::size_t i = 0; i < list.size(); ++i) {
          if (i > 0) out << ',';
          out << '"' << jsonEscape(list[i]) << '"';
        }
        out << ']';
      };
      out << "{\"schema\":\"atlantis.import_gltf/1\",\"ok\":true,\"reimport\":"
          << (command.reimport ? "true" : "false") << ",\"slug\":\"" << jsonEscape(slug)
          << "\",\"rootGuid\":\"" << as::toString(rootGuid) << "\",\"catalogPath\":\"content:"
          << jsonEscape(logicalPath) << "\",\"assets\":[";
      for (std::size_t i = 0; i < derived.size(); ++i) {
        if (i > 0) out << ',';
        out << "{\"guid\":\"" << jsonEscape(derived[i].guid) << "\",\"type\":\"" << jsonEscape(derived[i].type)
            << "\",\"subKey\":\"" << jsonEscape(derived[i].subKey) << "\"}";
      }
      out << "],\"keptGuids\":";
      emitGuidArray(keptGuids);
      out << ",\"addedGuids\":";
      emitGuidArray(addedGuids);
      out << ",\"removedGuids\":";
      emitGuidArray(removedGuids);
      out << "}\n";
    } else {
      out << (command.reimport ? "Reimported" : "Imported") << " glTF '" << slug << "' (rootGuid="
          << as::toString(rootGuid) << ", " << derived.size() << " cooked asset(s); kept=" << keptGuids.size()
          << ", added=" << addedGuids.size() << ", removed=" << removedGuids.size() << ")\n";
    }
    return kExitOk;
  }

  if (command.kind == CommandKind::Build) {
    std::string log;
    const fs::path cookedDir = ctx.projectRoot / fs::path(ctx.project.cookedDir);
    auto cooked = cookProjectAssets(ctx, cookedDir, false, log);
    if (cooked.isErr()) {
      err << "atlantis_project: " << cooked.error() << '\n';
      return kExitCommandFailed;
    }
    if (!isManagedProjectUpToDate(ctx, command.config)) {
      auto built = buildManagedProject(ctx, command.config, false, log);
      if (built.isErr()) {
        err << "atlantis_project: " << built.error() << '\n';
        return kExitCommandFailed;
      }
    }
    const fs::path stageRoot = cookedDir.parent_path();
    const fs::path logicDll = findBuiltGameLogicDll(ctx.projectRoot, ctx.project, command.config);
    auto compRes = runComponentsCliValidate(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, ctx.project,
                                            cookedDir / "asset_catalog.txt", logicDll, stageRoot,
                                            cookedDir / "scene_components_manifest.json", std::nullopt);
    if (compRes.isErr() || !compRes.value().ok) {
      err << "atlantis_project: component validation failed: "
          << (compRes.isErr() ? compRes.error() : compRes.value().diagnosticsArray) << '\n';
      return kExitCommandFailed;
    }
    out << "Built '" << ctx.project.name << "' (" << command.config << ", " << cooked.value() << " asset(s))\n";
    return kExitOk;
  }

  if (command.kind == CommandKind::Run) {
    const fs::path cookedDir = ctx.projectRoot / fs::path(ctx.project.cookedDir);
    if (!command.skipBuild) {
      std::string log;
      auto cooked = cookProjectAssets(ctx, cookedDir, false, log);
      if (cooked.isErr()) {
        err << "atlantis_project: " << cooked.error() << '\n';
        return kExitCommandFailed;
      }
      if (!isManagedProjectUpToDate(ctx, command.config)) {
        auto built = buildManagedProject(ctx, command.config, false, log);
        if (built.isErr()) {
          err << "atlantis_project: " << built.error() << '\n';
          return kExitCommandFailed;
        }
      }
    }
    if (!command.skipBuild || hasProjectComponentSidecars(ctx.projectRoot)) {
      const fs::path stageRoot = cookedDir.parent_path();
      const fs::path logicDll = findBuiltGameLogicDll(ctx.projectRoot, ctx.project, command.config);
      auto compRes = runComponentsCliValidate(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, ctx.project,
                                              cookedDir / "asset_catalog.txt", logicDll, stageRoot,
                                              cookedDir / "scene_components_manifest.json", std::nullopt);
      if (compRes.isErr() || !compRes.value().ok) {
        err << "atlantis_project: component validation failed: "
            << (compRes.isErr() ? compRes.error() : compRes.value().diagnosticsArray) << '\n';
        return kExitCommandFailed;
      }
    }

    const fs::path exe = builtExecutablePath(ctx, command.config);
    std::error_code ec;
    if (!fs::is_regular_file(exe, ec)) {
      err << "atlantis_project: built executable not found: " << exe.generic_string() << '\n';
      return kExitCommandFailed;
    }
    const fs::path catalog = ctx.projectRoot / fs::path(ctx.project.cookedDir) / "asset_catalog.txt";
    std::vector<std::string> runArgs = {
        "--catalog", catalog.generic_string(),
        "--scene-guid", as::toString(ctx.project.entrySceneGuid),
        "--sdk-root", ctx.sdkRoot.generic_string(),
    };
    if (command.maxFrames.has_value()) {
      runArgs.push_back("--max-frames");
      runArgs.push_back(std::to_string(*command.maxFrames));
    }
    if (command.remotePort.has_value()) {
      runArgs.push_back("--remote-port");
      runArgs.push_back(std::to_string(*command.remotePort));
    }
    if (command.sessionFile.has_value()) {
      runArgs.push_back("--session-file");
      runArgs.push_back(fs::absolute(*command.sessionFile, ec).generic_string());
    }
    if (command.replayPath.has_value()) {
      runArgs.push_back("--replay");
      runArgs.push_back(fs::absolute(*command.replayPath, ec).generic_string());
    }
    if (command.recordReplayPath.has_value()) {
      runArgs.push_back("--record-replay");
      runArgs.push_back(fs::absolute(*command.recordReplayPath, ec).generic_string());
    }
    if (command.timingJsonPath.has_value()) {
      runArgs.push_back("--timing-json");
      runArgs.push_back(fs::absolute(*command.timingJsonPath, ec).generic_string());
    }
    if (command.saveDir.has_value()) {
      runArgs.push_back("--save-dir");
      runArgs.push_back(fs::absolute(*command.saveDir, ec).generic_string());
    }
    if (command.noValidation) runArgs.push_back("--no-validation");

    const std::vector<std::pair<std::string, std::string>> env = {{"ATLANTIS_SDK_ROOT", ctx.sdkRoot.string()}};
    const auto proc = detail::runChildProcess(exe, runArgs, ctx.projectRoot, env, false);
    if (!proc.started) {
      err << "atlantis_project: " << proc.launchError << '\n';
      return kExitCommandFailed;
    }
    return proc.exitCode;
  }

  if (command.kind == CommandKind::Test) {
    struct Stage {
      std::string name;
      bool passed = false;
      std::string detail;
    };
    std::vector<Stage> stages;
    bool allOk = true;

    const auto emitSummary = [&]() {
      if (command.json) {
        out << "{\"ok\":" << (allOk ? "true" : "false") << ",\"project\":\"" << jsonEscape(ctx.project.name)
            << "\",\"stages\":[";
        for (std::size_t i = 0; i < stages.size(); ++i) {
          if (i > 0) out << ',';
          out << "{\"name\":\"" << jsonEscape(stages[i].name)
              << "\",\"passed\":" << (stages[i].passed ? "true" : "false") << ",\"detail\":\""
              << jsonEscape(stages[i].detail) << "\"}";
        }
        out << "]}\n";
      } else {
        for (const Stage& s : stages) {
          out << (s.passed ? "[PASS] " : "[FAIL] ") << s.name << ": " << s.detail << '\n';
        }
      }
    };

    // Stage 1: doctor
    const fs::path doctorExe = ctx.sdkRoot / fs::path(ctx.sdk.tools.doctor);
    const auto docProc = detail::runChildProcess(doctorExe, {"--project", ctx.projectRoot.generic_string(), "--json"},
                                                 ctx.projectRoot, {}, true);
    if (!docProc.started || docProc.exitCode != 0) {
      allOk = false;
      stages.push_back({"doctor", false, docProc.started ? docProc.output : docProc.launchError});
      emitSummary();
      return kExitCommandFailed;
    }
    stages.push_back({"doctor", true, "SDK, Vulkan, .NET, and project manifest healthy"});

    // Stage 2: cook
    std::string cookLog;
    const fs::path cookedDir = ctx.projectRoot / fs::path(ctx.project.cookedDir);
    auto cooked = cookProjectAssets(ctx, cookedDir, true, cookLog);
    if (cooked.isErr()) {
      allOk = false;
      stages.push_back({"cook", false, cooked.error()});
      emitSummary();
      return kExitCommandFailed;
    }
    stages.push_back({"cook", true, std::to_string(cooked.value()) + " asset(s) cooked"});

    // Stage 3: build (+ component validation & manifest staging)
    std::string buildLog;
    if (!isManagedProjectUpToDate(ctx, command.config)) {
      auto built = buildManagedProject(ctx, command.config, true, buildLog);
      if (built.isErr()) {
        allOk = false;
        stages.push_back({"build", false, built.error()});
        emitSummary();
        return kExitCommandFailed;
      }
    }
    {
      const fs::path stageRoot = cookedDir.parent_path();
      const fs::path logicDll = findBuiltGameLogicDll(ctx.projectRoot, ctx.project, command.config);
      auto compRes = runComponentsCliValidate(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, ctx.project,
                                              cookedDir / "asset_catalog.txt", logicDll, stageRoot,
                                              cookedDir / "scene_components_manifest.json", std::nullopt);
      if (compRes.isErr() || !compRes.value().ok) {
        allOk = false;
        stages.push_back({"components", false,
                          compRes.isErr() ? compRes.error() : compRes.value().diagnosticsArray});
        emitSummary();
        return kExitCommandFailed;
      }
    }
    stages.push_back({"build", true, "dotnet build (" + command.config + ") succeeded"});

    // Stage 4: live Vulkan smoke or deterministic replay
    const fs::path exe = builtExecutablePath(ctx, command.config);
    const fs::path catalog = cookedDir / "asset_catalog.txt";
    std::error_code absEc;
    std::vector<std::string> smokeArgs = {
        "--catalog", catalog.generic_string(),
        "--scene-guid", as::toString(ctx.project.entrySceneGuid),
        "--sdk-root", ctx.sdkRoot.generic_string(),
    };
    if (command.replayPath.has_value()) {
      smokeArgs.push_back("--replay");
      smokeArgs.push_back(fs::absolute(*command.replayPath, absEc).generic_string());
    }
    if (command.maxFrames.has_value()) {
      smokeArgs.push_back("--max-frames");
      smokeArgs.push_back(std::to_string(*command.maxFrames));
    }
    if (command.timingJsonPath.has_value()) {
      smokeArgs.push_back("--timing-json");
      smokeArgs.push_back(fs::absolute(*command.timingJsonPath, absEc).generic_string());
    }
    if (command.saveDir.has_value()) {
      smokeArgs.push_back("--save-dir");
      smokeArgs.push_back(fs::absolute(*command.saveDir, absEc).generic_string());
    }
    if (command.noValidation) smokeArgs.push_back("--no-validation");
    const std::vector<std::pair<std::string, std::string>> env = {{"ATLANTIS_SDK_ROOT", ctx.sdkRoot.string()}};
    const auto smokeProc = detail::runChildProcess(exe, smokeArgs, ctx.projectRoot, env, true);
    if (!smokeProc.started) {
      allOk = false;
      stages.push_back({"smoke", false, smokeProc.launchError});
    } else if (smokeProc.exitCode != 0) {
      allOk = false;
      stages.push_back({"smoke", false, "game exited with code " + std::to_string(smokeProc.exitCode)});
    } else if (hasValidationOrRuntimeError(smokeProc.output)) {
      allOk = false;
      stages.push_back({"smoke", false, "Vulkan validation or runtime error detected in log"});
    } else if (command.replayPath.has_value()) {
      stages.push_back({"smoke", true, "replayed " + command.replayPath->filename().generic_string() + " cleanly"});
    } else {
      stages.push_back({"smoke", true, "ran " + std::to_string(command.maxFrames.value_or(5)) + " frame(s) cleanly"});
    }

    emitSummary();
    return allOk ? kExitOk : kExitCommandFailed;
  }

  if (command.kind == CommandKind::Publish) {
    fs::path outDir = command.outputDir.empty()
                          ? (ctx.projectRoot / "dist" / (ctx.project.name + "-win-x64"))
                          : command.outputDir;
    outDir = outDir.lexically_normal();
    if (outDir.filename().empty() && outDir.has_parent_path()) outDir = outDir.parent_path();
    std::error_code ec;
    const fs::path parentDir = outDir.has_parent_path() ? outDir.parent_path() : fs::current_path(ec);
    fs::create_directories(parentDir, ec);
    const fs::path stagingDir = parentDir / (outDir.filename().string() + ".atlantis_staging");
    const fs::path backupDir = parentDir / (outDir.filename().string() + ".atlantis_backup");
    fs::remove_all(stagingDir, ec);
    fs::create_directories(stagingDir, ec);
    if (ec) {
      err << "atlantis_project: cannot create publish staging directory: " << stagingDir.generic_string() << '\n';
      return kExitCommandFailed;
    }
    const auto failPublish = [&](const std::string& msg) -> int {
      std::error_code cec;
      fs::remove_all(stagingDir, cec);
      err << "atlantis_project: " << msg << '\n';
      return kExitCommandFailed;
    };

    // 1. Cook project assets directly into <staging>/cooked/.
    std::string log;
    auto cooked = cookProjectAssets(ctx, stagingDir / "cooked", false, log);
    if (cooked.isErr()) return failPublish("publish cook failed: " + cooked.error());

    // 2. Publish managed Launcher + GameLogic + Atlantis.Engine + Atlantis.Gameplay.
    const fs::path launcher = ctx.projectRoot / fs::path(ctx.project.gameplay.launcherProject);
    std::vector<std::string> pubArgs = {"publish", launcher.generic_string(), "-c", command.config, "-o",
                                        stagingDir.generic_string(), "--nologo"};
    if (command.selfContained) {
      pubArgs.push_back("-r");
      pubArgs.push_back("win-x64");
      pubArgs.push_back("--self-contained");
      pubArgs.push_back("true");
    } else {
      pubArgs.push_back("--no-self-contained");
    }
    const std::vector<std::pair<std::string, std::string>> env = {{"ATLANTIS_SDK_ROOT", ctx.sdkRoot.string()}};
    const auto pubProc = detail::runChildProcess("dotnet", pubArgs, ctx.projectRoot, env, false);
    if (!pubProc.started || pubProc.exitCode != 0) return failPublish("dotnet publish failed");

    // 2b. Validate and stage normalized scene component sidecars + manifest against the exact published assembly (Spec 0218 R5).
    const std::string logicDllName = ctx.project.gameplay.logicAssembly + ".dll";
    const fs::path stagedLogicDll = stagingDir / logicDllName;
    auto compRes = runComponentsCliValidate(
        ctx.sdkRoot, ctx.sdk, ctx.projectRoot, ctx.project, stagingDir / "cooked" / "asset_catalog.txt",
        stagedLogicDll, stagingDir, stagingDir / "cooked" / "scene_components_manifest.json", std::nullopt);
    if (compRes.isErr() || !compRes.value().ok) {
      return failPublish("component validation failed: " +
                         (compRes.isErr() ? compRes.error() : compRes.value().diagnosticsArray));
    }

    // 3. Stage native C ABI DLL, shaders, fallback assets, and project/package manifests.
    const fs::path capiSrc = ctx.sdkRoot / "bin" / "atlantis_runtime_capi.dll";
    fs::copy_file(capiSrc, stagingDir / "atlantis_runtime_capi.dll", fs::copy_options::overwrite_existing, ec);
    if (ec) return failPublish("failed to copy atlantis_runtime_capi.dll from SDK");
    auto shadersCopied = copySdkShadersToPackage(ctx, stagingDir / "shaders");
    if (shadersCopied.isErr()) return failPublish(shadersCopied.error());
    const fs::path dstAssets = stagingDir / "assets";
    fs::create_directories(dstAssets, ec);
    const std::pair<std::string, std::string> assetCopies[] = {
        {ctx.sdk.assets.minimalCube, "minimal_cube.amesh"},
        {ctx.sdk.assets.minimalCubeMeta, "minimal_cube.amesh.meta"},
        {ctx.sdk.assets.defaultEnvironment, "default_environment.aenv"},
        {ctx.sdk.assets.defaultEnvironmentMeta, "default_environment.aenv.meta"},
    };
    for (const auto& [rel, name] : assetCopies) {
      fs::copy_file(ctx.sdkRoot / fs::path(rel), dstAssets / name, fs::copy_options::overwrite_existing, ec);
      if (ec) return failPublish("failed to copy SDK asset " + rel);
    }
    fs::copy_file(ctx.projectRoot / "atlantis.project.json", stagingDir / "atlantis.project.json",
                  fs::copy_options::overwrite_existing, ec);
    if (ec) return failPublish("failed to copy atlantis.project.json");
    const fs::path srcAudio = ctx.projectRoot / "assets" / "audio";
    if (fs::is_directory(srcAudio, ec)) {
      fs::copy(srcAudio, dstAssets / "audio",
               fs::copy_options::recursive | fs::copy_options::overwrite_existing, ec);
      if (ec) return failPublish("failed to copy project assets/audio/");
    }

    std::ostringstream pkgJson;
    pkgJson << "{\n"
            << "  \"schemaVersion\": 1,\n"
            << "  \"name\": \"" << jsonEscape(ctx.project.name) << "\",\n"
            << "  \"engineVersion\": \"" << pm::toString(ctx.sdk.engineVersion) << "\",\n"
            << "  \"platform\": \"win-x64\",\n"
            << "  \"configuration\": \"" << jsonEscape(command.config) << "\",\n"
            << "  \"selfContained\": " << (command.selfContained ? "true" : "false") << ",\n"
            << "  \"executable\": \"" << jsonEscape(ctx.project.name) << ".exe\",\n"
            << "  \"entrySceneGuid\": \"" << as::toString(ctx.project.entrySceneGuid) << "\",\n"
            << "  \"catalog\": \"cooked/asset_catalog.txt\",\n"
            << "  \"shaderManifest\": \"shaders/shader_manifest.json\",\n"
            << "  \"componentsManifest\": \"cooked/scene_components_manifest.json\"\n"
            << "}\n";
    if (!writeFileText(stagingDir / "package_manifest.json", pkgJson.str())) {
      return failPublish("failed to write package_manifest.json");
    }

    // 4. Atomic swap into outDir so failure preserves any prior valid package (Spec 0218 R5 / T15).
    fs::remove_all(backupDir, ec);
    const bool hadExisting = fs::exists(outDir, ec);
    if (hadExisting) {
      fs::rename(outDir, backupDir, ec);
      if (ec) return failPublish("failed to move prior package aside: " + ec.message());
    }
    fs::rename(stagingDir, outDir, ec);
    if (ec) {
      std::error_code rec;
      if (hadExisting) fs::rename(backupDir, outDir, rec);
      return failPublish("failed to commit staged package: " + ec.message());
    }
    if (hadExisting) fs::remove_all(backupDir, ec);

    out << "Published '" << ctx.project.name << "' (" << command.config << ") -> " << outDir.generic_string() << '\n';
    return kExitOk;
  }

  return kExitUsageOrConfigError;
}

}  // namespace atlantis::tools::project_cli
