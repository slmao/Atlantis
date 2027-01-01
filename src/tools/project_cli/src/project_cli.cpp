#include <atlantis/tools/project_cli/project_cli.h>

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_catalog_source.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/guid_mint.h>
#include <atlantis/asset_system/material_source.h>
#include <atlantis/shader_system/shader_manifest.h>
#include <atlantis/tools/project_model/project_diagnostics.h>

#include "process_util.h"

#include <algorithm>
#include <array>
#include <cctype>
#include <charconv>
#include <chrono>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <set>
#include <sstream>
#include <tuple>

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

[[nodiscard]] std::string toLowerAscii(std::string_view text) {
  std::string out;
  out.reserve(text.size());
  for (char c : text) out.push_back(static_cast<char>(std::tolower(static_cast<unsigned char>(c))));
  return out;
}

[[nodiscard]] std::uint32_t readU32Le(std::string_view bytes, std::size_t offset) noexcept {
  const auto b = [&](std::size_t i) -> std::uint32_t {
    return static_cast<std::uint32_t>(static_cast<unsigned char>(bytes[offset + i]));
  };
  return b(0) | (b(1) << 8u) | (b(2) << 16u) | (b(3) << 24u);
}

[[nodiscard]] bool isGlbSource(const fs::path& path, std::string_view bytes) {
  if (toLowerAscii(path.extension().generic_string()) == ".glb") return true;
  return bytes.size() >= 4u && bytes.substr(0, 4u) == "glTF";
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

[[nodiscard]] atlantis::Result<std::vector<std::string>, std::string> extractGltfOrGlbExternalUris(
    const fs::path& sourcePath, std::string_view fileBytes) {
  if (isGlbSource(sourcePath, fileBytes)) {
    auto jsonChunk = extractGlbJsonChunk(fileBytes);
    if (jsonChunk.isErr()) return atlantis::Result<std::vector<std::string>, std::string>::Err(jsonChunk.error());
    return extractGltfExternalUris(jsonChunk.value());
  }
  return extractGltfExternalUris(fileBytes);
}

using Clock = std::chrono::steady_clock;

[[nodiscard]] double elapsedMs(Clock::time_point start) noexcept {
  return std::chrono::duration<double, std::milli>(Clock::now() - start).count();
}

[[nodiscard]] std::string fileStampToken(const fs::path& p) {
  std::error_code ec;
  if (!fs::is_regular_file(p, ec)) return "missing";
  const auto sz = fs::file_size(p, ec);
  if (ec) return "err";
  const auto mt = fs::last_write_time(p, ec);
  if (ec) return "err";
  const auto ticks = std::chrono::duration_cast<std::chrono::nanoseconds>(mt.time_since_epoch()).count();
  return std::to_string(sz) + ":" + std::to_string(ticks);
}

struct CookResult {
  std::size_t assetCount = 0;
  bool cached = false;
};

enum class CookCacheMode { Incremental, ForceRecookAndStamp, FreshNoStamp };

[[nodiscard]] std::vector<fs::path> collectSiblingAnimAppendGltfs(const fs::path& baseGltfPath) {
  std::vector<fs::path> out;
  std::error_code ec;
  const fs::path parent = baseGltfPath.parent_path();
  if (!fs::is_directory(parent, ec)) return out;
  const fs::path normBase = fs::weakly_canonical(baseGltfPath, ec);
  for (const auto& entry : fs::directory_iterator(parent, ec)) {
    if (!entry.is_regular_file(ec)) continue;
    const std::string fname = entry.path().filename().generic_string();
    if (fname.size() <= 10u || !fname.ends_with(".anim.gltf")) continue;
    const fs::path normEntry = fs::weakly_canonical(entry.path(), ec);
    if (normEntry == normBase) continue;
    out.push_back(entry.path());
  }
  std::sort(out.begin(), out.end(), [](const fs::path& a, const fs::path& b) {
    return a.filename().generic_string() < b.filename().generic_string();
  });
  return out;
}

[[nodiscard]] std::string_view hostDesktopPlatform() noexcept {
#if defined(__APPLE__)
  return "macos";
#elif defined(__linux__)
  return "linux";
#else
  return "windows";
#endif
}

[[nodiscard]] bool looksLikeNormalMapPath(std::string_view logicalPath) {
  std::string lower;
  lower.reserve(logicalPath.size());
  for (char c : logicalPath) lower.push_back(static_cast<char>(std::tolower(static_cast<unsigned char>(c))));
  return lower.find("_normal") != std::string::npos || lower.find("_nrm") != std::string::npos ||
         lower.find("_norm") != std::string::npos || lower.find("normalgl") != std::string::npos ||
         lower.find("_bump") != std::string::npos;
}

[[nodiscard]] atlantis::Result<CookResult, std::string> cookProjectAssets(
    const LoadedContext& ctx,
    const fs::path& cookedOutDir,
    bool captureOutput,
    std::string& capturedLog,
    CookCacheMode cacheMode = CookCacheMode::FreshNoStamp,
    const TextureCookOptions& textureOptions = {}) {
  using R = atlantis::Result<CookResult, std::string>;
  auto planRes = buildCookPlan(ctx.projectRoot, ctx.project);
  if (planRes.isErr()) return R::Err(planRes.error());
  const auto& steps = planRes.value();

  const std::string stamp =
      computeCookCacheStamp(ctx.projectRoot, ctx.project, ctx.sdkRoot, ctx.sdk, steps, textureOptions);
  if (cacheMode == CookCacheMode::Incremental && isCookCacheFresh(cookedOutDir, stamp)) {
    return R::Ok(CookResult{steps.size(), true});
  }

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

      // Spec 0315 R4 / ADR 0349 D2: auto-append sorted sibling *.anim.gltf clips into the character's .animlib.json.
      const fs::path libPath = importDir / (slug + ".animlib.json");
      if (fs::is_regular_file(libPath, ec)) {
        const auto baseGuidParsed = as::parseAssetGuid(step.guid);
        for (const fs::path& animGltf : collectSiblingAnimAppendGltfs(step.sourcePath)) {
          const std::string fname = animGltf.filename().generic_string();
          const std::string animSlug = sanitizeSlug(fname.substr(0, fname.size() - 10u));
          const fs::path appendOutDir = importDir / ("_append_" + animSlug);
          fs::remove_all(appendOutDir, ec);
          std::vector<std::string> appendArgs = {
              "--input=" + animGltf.generic_string(),
              "--append-to-library=" + libPath.generic_string(),
              "--output-dir=" + appendOutDir.generic_string(),
              "--name=" + animSlug,
              "--content-root=" + step.sourcePath.parent_path().generic_string(),
              "--catalog-source=" + catalogSource.generic_string(),
          };
          if (baseGuidParsed.isOk()) {
            appendArgs.push_back("--source-guid=" + as::toString(baseGuidParsed.value()));
          }
          const auto appProc = detail::runChildProcess(importer, appendArgs, ctx.projectRoot, {}, captureOutput);
          capturedLog += appProc.output;
          if (!appProc.started) return R::Err(appProc.launchError);
          if (appProc.exitCode != 0) {
            return R::Err("atlantis_gltf_importer --append-to-library failed for " + animGltf.generic_string() +
                          " (exit " + std::to_string(appProc.exitCode) + ")");
          }
          const fs::path appendedAanim = appendOutDir / (animSlug + ".aanim");
          const fs::path appendedLib = appendOutDir / (animSlug + ".animlib.json");
          if (fs::is_regular_file(appendedAanim, ec)) {
            fs::copy_file(appendedAanim, importDir / (animSlug + ".aanim"),
                          fs::copy_options::overwrite_existing, ec);
            if (ec) return R::Err("failed to stage appended .aanim for " + animSlug);
          }
          if (fs::is_regular_file(appendedLib, ec)) {
            fs::copy_file(appendedLib, libPath, fs::copy_options::overwrite_existing, ec);
            if (ec) return R::Err("failed to update merged .animlib.json for " + slug);
          }
          fs::remove_all(appendOutDir, ec);
        }
      }

      const std::vector<std::string> cookManifestArgs = {
          "--kind=cook-manifest",
          "--import-dir=" + importDir.generic_string(),
          "--cooked-dir=" + importCookedDir.generic_string(),
          "--content-parent=" + contentParent.generic_string(),
          "--texture-format=" + textureOptions.resolvedFormat,
          "--target-platform=" + textureOptions.targetPlatform,
          std::string("--generate-mips=") + (textureOptions.generateMipmaps ? "on" : "off"),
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
      if (step.kind == "texture") {
        args.push_back("--stamp=" + (cookedOutDir / ("t-" + step.guid + ".stamp")).generic_string());
        if (!step.colorSpace.empty()) {
          args.push_back("--color-space=" + step.colorSpace);
        }
        args.push_back("--texture-format=" + textureOptions.resolvedFormat);
        args.push_back("--target-platform=" + textureOptions.targetPlatform);
        args.push_back(std::string("--generate-mips=") + (textureOptions.generateMipmaps ? "on" : "off"));
        if (step.colorSpace == "unorm" && looksLikeNormalMapPath(step.logicalPath)) {
          args.push_back("--texture-usage=normal");
        }
      } else if (step.kind == "environment") {
        args.push_back("--stamp=" + (cookedOutDir / ("e-" + step.guid + ".stamp")).generic_string());
      }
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
  if (cacheMode != CookCacheMode::FreshNoStamp) {
    (void)writeFileText(cookedOutDir / ".atlantis_cook_stamp", stamp);
  }
  return R::Ok(CookResult{steps.size(), false});
}

[[nodiscard]] fs::path managedBuildStampPath(const LoadedContext& ctx, std::string_view config) {
  return (ctx.projectRoot / fs::path(ctx.project.cookedDir)).parent_path() /
         (".atlantis_build_stamp_" + std::string(config));
}

[[nodiscard]] std::string computeManagedBuildStamp(const LoadedContext& ctx, std::string_view config) {
  std::ostringstream ss;
  ss << "managed_build_stamp_v1\n";
  ss << "config=" << config << '\n';
  ss << "manifest=" << fileStampToken(ctx.projectRoot / "atlantis.project.json") << '\n';
  ss << "sdk_props=" << fileStampToken(ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Sdk.props") << '\n';
  ss << "engine=" << fileStampToken(ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Engine.dll") << '\n';
  ss << "gen=" << fileStampToken(ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Engine.Generators.dll") << '\n';
  ss << "gp=" << fileStampToken(ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Gameplay.dll") << '\n';

  std::error_code ec;
  std::vector<fs::path> inputs;
  const fs::path srcDir = ctx.projectRoot / "src";
  if (fs::is_directory(srcDir, ec)) {
    for (fs::recursive_directory_iterator it(srcDir, ec), end; it != end && !ec; it.increment(ec)) {
      if (it->is_directory(ec)) {
        const std::string name = it->path().filename().generic_string();
        if (name == "bin" || name == "obj") it.disable_recursion_pending();
        continue;
      }
      const std::string ext = it->path().extension().generic_string();
      if (ext == ".cs" || ext == ".csproj" || ext == ".props" || ext == ".targets") {
        inputs.push_back(it->path());
      }
    }
  }
  std::sort(inputs.begin(), inputs.end());
  for (const fs::path& p : inputs) {
    ss << "src=" << p.lexically_relative(ctx.projectRoot).generic_string() << '|' << fileStampToken(p) << '\n';
  }
  return ss.str();
}

[[nodiscard]] atlantis::Result<bool, std::string> buildManagedProject(const LoadedContext& ctx,
                                                                      std::string_view config,
                                                                      bool suppressConsoleOutput,
                                                                      std::string& capturedLog,
                                                                      std::ostream* consoleOut = nullptr) {
  using R = atlantis::Result<bool, std::string>;
  const fs::path launcher = ctx.projectRoot / fs::path(ctx.project.gameplay.launcherProject);
  const std::vector<std::pair<std::string, std::string>> env = {{"ATLANTIS_SDK_ROOT", ctx.sdkRoot.string()}};

  const bool tryNoRestore = isNoRestoreEligible(ctx.projectRoot, ctx.project, ctx.sdkRoot);
  auto runDotnet = [&](bool noRestore) {
    std::vector<std::string> args = {"build", launcher.generic_string(), "-c", std::string(config), "--nologo"};
    if (noRestore) args.push_back("--no-restore");
    return detail::runChildProcess("dotnet", args, ctx.projectRoot, env, true);
  };

  auto proc = runDotnet(tryNoRestore);
  bool usedNoRestore = tryNoRestore;
  if (tryNoRestore && proc.started && proc.exitCode != 0 &&
      (proc.output.find("NETSDK1004") != std::string::npos ||
       proc.output.find("project.assets.json") != std::string::npos)) {
    proc = runDotnet(false);
    usedNoRestore = false;
  }

  capturedLog += proc.output;
  if (!suppressConsoleOutput && consoleOut != nullptr && !proc.output.empty()) {
    (*consoleOut) << proc.output;
  }
  if (!proc.started) return R::Err(proc.launchError);
  if (proc.exitCode != 0) return R::Err("dotnet build failed (exit " + std::to_string(proc.exitCode) + ")");

  std::error_code ec;
  const fs::path stampFile = managedBuildStampPath(ctx, config);
  fs::create_directories(stampFile.parent_path(), ec);
  (void)writeFileText(stampFile, computeManagedBuildStamp(ctx, config));
  return R::Ok(usedNoRestore);
}

#if defined(_WIN32)
constexpr const char* kHostRid = "win-x64";
constexpr const char* kHostExeSuffix = ".exe";
constexpr const char* kHostCapiLibName = "atlantis_runtime_capi.dll";
#else
constexpr const char* kHostRid = "linux-x64";
constexpr const char* kHostExeSuffix = "";
constexpr const char* kHostCapiLibName = "libatlantis_runtime_capi.so";
#endif

[[nodiscard]] fs::path builtExecutablePath(const LoadedContext& ctx, std::string_view config) {
  const fs::path launcherDir = (ctx.projectRoot / fs::path(ctx.project.gameplay.launcherProject)).parent_path();
  return launcherDir / "bin" / std::string(config) / "net10.0" / (ctx.project.name + kHostExeSuffix);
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

// Skips redundant dotnet build when C# inputs are unchanged (Spec 0218 R5, Spec 0223 R1).
[[nodiscard]] bool isManagedProjectUpToDate(const LoadedContext& ctx, std::string_view config) {
  std::error_code ec;
  const fs::path exe = builtExecutablePath(ctx, config);
  const fs::path logicDll = findBuiltGameLogicDll(ctx.projectRoot, ctx.project, config);
  if (!fs::is_regular_file(exe, ec) || !fs::is_regular_file(logicDll, ec)) return false;

  const fs::path stampFile = managedBuildStampPath(ctx, config);
  if (fs::is_regular_file(stampFile, ec)) {
    return readFileText(stampFile) == computeManagedBuildStamp(ctx, config);
  }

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
  if (isNewer(ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Sdk.props")) return false;
  if (isNewer(ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Engine.dll")) return false;
  if (isNewer(ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Engine.Generators.dll")) return false;
  if (isNewer(ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Gameplay.dll")) return false;

  const fs::path srcDir = ctx.projectRoot / "src";
  if (fs::is_directory(srcDir, ec)) {
    for (fs::recursive_directory_iterator it(srcDir, ec), end; it != end && !ec; it.increment(ec)) {
      if (it->is_directory(ec)) {
        const std::string name = it->path().filename().generic_string();
        if (name == "bin" || name == "obj") it.disable_recursion_pending();
        continue;
      }
      const std::string ext = it->path().extension().generic_string();
      if ((ext == ".cs" || ext == ".csproj" || ext == ".props" || ext == ".targets") && isNewer(it->path())) {
        return false;
      }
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
  bool cached = false;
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
    const std::optional<std::string>& impactQuery,
    CookCacheMode cacheMode = CookCacheMode::FreshNoStamp) {
  using R = atlantis::Result<ComponentCliResult, std::string>;
  if (!sdk.tools.componentsTool.has_value()) {
    return R::Ok(ComponentCliResult{});
  }
  const fs::path toolDll = sdkRoot / fs::path(*sdk.tools.componentsTool);
  std::error_code ec;
  if (!fs::is_regular_file(toolDll, ec)) {
    return R::Err("SDK componentsTool not found: " + toolDll.generic_string());
  }

  std::string compStamp;
  if (cacheMode != CookCacheMode::FreshNoStamp && cookedCatalog.has_value() && stageRoot.has_value() &&
      manifestOut.has_value() && !impactQuery.has_value()) {
    compStamp = computeComponentsCacheStamp(sdkRoot, sdk, projectRoot, *cookedCatalog, schemaAssembly);
    if (cacheMode == CookCacheMode::Incremental &&
        isComponentsCacheFresh(projectRoot, *stageRoot, *manifestOut, compStamp)) {
      ComponentCliResult cached;
      cached.ok = true;
      cached.cached = true;
      return R::Ok(std::move(cached));
    }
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
  if (res.ok && cacheMode != CookCacheMode::FreshNoStamp && !compStamp.empty() && manifestOut.has_value()) {
    (void)writeFileText(manifestOut->parent_path() / ".atlantis_components_stamp", compStamp);
  }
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

// Offline derived Jolt shape cooking step wired into build/run/test/publish (Spec 0350 R3 / ADR 0384 D2).
[[nodiscard]] atlantis::Result<bool, std::string> runPhysicsShapesCook(
    const fs::path& sdkRoot,
    const pm::SdkManifest& sdk,
    const fs::path& projectRoot,
    const fs::path& stageRoot,
    const fs::path& cookedDir,
    CookCacheMode cacheMode) {
  using R = atlantis::Result<bool, std::string>;
  std::error_code ec;
  const fs::path compManifest = cookedDir / "scene_components_manifest.json";
  const fs::path catalogPath = cookedDir / "asset_catalog.txt";
  if (!fs::is_regular_file(compManifest, ec) || !fs::is_regular_file(catalogPath, ec)) {
    return R::Ok(true);
  }
  const fs::path cookerExe = sdkRoot / fs::path(sdk.tools.assetCooker);
  if (!fs::is_regular_file(cookerExe, ec)) {
    return R::Err("SDK asset_cooker not found for cook-physics: " + cookerExe.generic_string());
  }
  std::vector<std::string> args = {
      "--kind=cook-physics",
      "--catalog=" + catalogPath.generic_string(),
      "--components-manifest=" + compManifest.generic_string(),
      "--stage-root=" + stageRoot.generic_string(),
      "--output-dir=" + (cookedDir / "physics_shapes").generic_string(),
      "--manifest-out=" + (cookedDir / "physics_shapes_manifest.json").generic_string(),
      "--project-root=" + projectRoot.generic_string(),
  };
  if (cacheMode == CookCacheMode::ForceRecookAndStamp) args.push_back("--force");
  const auto proc = detail::runChildProcess(cookerExe.string(), args, projectRoot, {}, true);
  if (!proc.started) return R::Err("failed to launch atlantis_asset_cooker cook-physics: " + proc.launchError);
  if (proc.exitCode != 0) {
    return R::Err("atlantis_asset_cooker cook-physics failed (exit " + std::to_string(proc.exitCode) + "): " +
                  proc.output);
  }
  return R::Ok(true);
}

[[nodiscard]] bool hasProjectUiAssets(const fs::path& projectRoot) {
  std::error_code ec;
  return fs::is_directory(projectRoot / "assets" / "ui", ec);
}

struct UiCliResult {
  bool ok = true;
  bool cached = false;
  std::string diagnosticsArray = "[]";
  std::string rawOutput;
};

[[nodiscard]] atlantis::Result<UiCliResult, std::string> runUiCliCheck(
    const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& projectRoot) {
  using R = atlantis::Result<UiCliResult, std::string>;
  if (!hasProjectUiAssets(projectRoot)) return R::Ok(UiCliResult{});
  if (!sdk.tools.uiTool.has_value()) return R::Err("SDK uiTool unavailable for assets/ui validation");
  const fs::path toolDll = sdkRoot / fs::path(*sdk.tools.uiTool);
  std::error_code ec;
  if (!fs::is_regular_file(toolDll, ec)) return R::Err("SDK uiTool not found: " + toolDll.generic_string());

  const std::vector<std::string> args = {
      toolDll.generic_string(), "check-project", "--ui-dir", (projectRoot / "assets" / "ui").generic_string()};
  const auto proc = detail::runChildProcess("dotnet", args, projectRoot, {}, true);
  if (!proc.started) return R::Err("failed to launch Atlantis.Ui.Cli: " + proc.launchError);
  UiCliResult res;
  res.ok = (proc.exitCode == 0);
  res.rawOutput = proc.output;
  res.diagnosticsArray = extractJsonArrayField(proc.output, "diagnostics");
  return R::Ok(std::move(res));
}

[[nodiscard]] atlantis::Result<UiCliResult, std::string> runUiCliBuildPackage(
    const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& projectRoot,
    const fs::path& uiOutDir, CookCacheMode cacheMode = CookCacheMode::FreshNoStamp) {
  using R = atlantis::Result<UiCliResult, std::string>;
  if (!hasProjectUiAssets(projectRoot)) return R::Ok(UiCliResult{});
  if (!sdk.tools.uiTool.has_value()) return R::Err("SDK uiTool unavailable for assets/ui packaging");
  const fs::path toolDll = sdkRoot / fs::path(*sdk.tools.uiTool);
  std::error_code ec;
  if (!fs::is_regular_file(toolDll, ec)) return R::Err("SDK uiTool not found: " + toolDll.generic_string());

  std::string uiStamp;
  if (cacheMode != CookCacheMode::FreshNoStamp) {
    uiStamp = computeUiCacheStamp(sdkRoot, sdk, projectRoot);
    if (cacheMode == CookCacheMode::Incremental && isUiCacheFresh(uiOutDir, uiStamp)) {
      UiCliResult cached;
      cached.ok = true;
      cached.cached = true;
      return R::Ok(std::move(cached));
    }
  }

  const std::vector<std::string> args = {
      toolDll.generic_string(), "build-package",
      "--ui-dir", (projectRoot / "assets" / "ui").generic_string(),
      "--out", uiOutDir.generic_string()};
  const auto proc = detail::runChildProcess("dotnet", args, projectRoot, {}, true);
  if (!proc.started) return R::Err("failed to launch Atlantis.Ui.Cli: " + proc.launchError);
  UiCliResult res;
  res.ok = (proc.exitCode == 0);
  res.rawOutput = proc.output;
  res.diagnosticsArray = extractJsonArrayField(proc.output, "diagnostics");
  if (res.ok && cacheMode != CookCacheMode::FreshNoStamp && !uiStamp.empty()) {
    (void)writeFileText(uiOutDir.parent_path() / ".atlantis_ui_stamp", uiStamp);
  }
  return R::Ok(std::move(res));
}

[[nodiscard]] bool isAnimationAuthoringFileName(std::string_view fname) noexcept {
  return fname.ends_with(".animcontroller.json") || fname.ends_with(".animbinding.json") ||
         fname.ends_with(".animoverride.json") || fname.ends_with(".clipmeta.json") ||
         fname.ends_with(".animclip.json");
}

[[nodiscard]] bool isAnimationCacheInputFileName(std::string_view fname) noexcept {
  return isAnimationAuthoringFileName(fname) || fname.ends_with(".animlib.json") || fname.ends_with(".aanim");
}

[[nodiscard]] bool hasProjectAnimationAssets(const fs::path& projectRoot) {
  std::error_code ec;
  const fs::path assetsDir = projectRoot / "assets";
  if (!fs::is_directory(assetsDir, ec)) return false;
  for (const auto& entry : fs::recursive_directory_iterator(assetsDir, ec)) {
    if (!entry.is_regular_file(ec)) continue;
    if (isAnimationAuthoringFileName(entry.path().filename().string())) return true;
  }
  return false;
}

struct AnimCliResult {
  bool ok = true;
  bool cached = false;
  std::string diagnosticsArray = "[]";
  std::string rawOutput;
};

[[nodiscard]] atlantis::Result<AnimCliResult, std::string> runAnimCliCheck(
    const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& projectRoot) {
  using R = atlantis::Result<AnimCliResult, std::string>;
  if (!hasProjectAnimationAssets(projectRoot)) return R::Ok(AnimCliResult{});
  if (!sdk.tools.animTool.has_value()) return R::Err("SDK animTool unavailable for animation asset validation");
  const fs::path toolDll = sdkRoot / fs::path(*sdk.tools.animTool);
  std::error_code ec;
  if (!fs::is_regular_file(toolDll, ec)) return R::Err("SDK animTool not found: " + toolDll.generic_string());

  const std::vector<std::string> args = {toolDll.generic_string(), "validate", "--dir", projectRoot.generic_string()};
  const auto proc = detail::runChildProcess("dotnet", args, projectRoot, {}, true);
  if (!proc.started) return R::Err("failed to launch Atlantis.Animation.Cli: " + proc.launchError);
  AnimCliResult res;
  res.ok = (proc.exitCode == 0);
  res.rawOutput = proc.output;
  res.diagnosticsArray = extractJsonArrayField(proc.output, "errors");
  return R::Ok(std::move(res));
}

[[nodiscard]] atlantis::Result<AnimCliResult, std::string> runAnimCliBuildPackage(
    const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& projectRoot,
    const fs::path& animOutDir, const fs::path& cookedDir = {},
    CookCacheMode cacheMode = CookCacheMode::FreshNoStamp) {
  using R = atlantis::Result<AnimCliResult, std::string>;
  if (!hasProjectAnimationAssets(projectRoot)) return R::Ok(AnimCliResult{});
  if (!sdk.tools.animTool.has_value()) return R::Err("SDK animTool unavailable for animation asset packaging");
  const fs::path toolDll = sdkRoot / fs::path(*sdk.tools.animTool);
  std::error_code ec;
  if (!fs::is_regular_file(toolDll, ec)) return R::Err("SDK animTool not found: " + toolDll.generic_string());

  std::string animStamp;
  if (cacheMode != CookCacheMode::FreshNoStamp) {
    animStamp = computeAnimCacheStamp(sdkRoot, sdk, projectRoot);
    if (cacheMode == CookCacheMode::Incremental && isAnimCacheFresh(animOutDir, animStamp)) {
      AnimCliResult cached;
      cached.ok = true;
      cached.cached = true;
      return R::Ok(std::move(cached));
    }
  }

  std::vector<std::string> args = {
      toolDll.generic_string(), "package",
      "--dir", projectRoot.generic_string(),
      "--out", animOutDir.generic_string()};
  if (!cookedDir.empty()) {
    args.push_back("--cooked-dir");
    args.push_back(cookedDir.generic_string());
  }
  const auto proc = detail::runChildProcess("dotnet", args, projectRoot, {}, true);
  if (!proc.started) return R::Err("failed to launch Atlantis.Animation.Cli: " + proc.launchError);
  AnimCliResult res;
  res.ok = (proc.exitCode == 0);
  res.rawOutput = proc.output;
  res.diagnosticsArray = extractJsonArrayField(proc.output, "errors");
  if (res.ok && cacheMode != CookCacheMode::FreshNoStamp && !animStamp.empty()) {
    (void)writeFileText(animOutDir.parent_path() / ".atlantis_anim_stamp", animStamp);
  }
  return R::Ok(std::move(res));
}

[[nodiscard]] atlantis::Result<AnimCliResult, std::string> runAnimCliIsolatedVerify(
    const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& animPackageDir) {
  using R = atlantis::Result<AnimCliResult, std::string>;
  if (!sdk.tools.animTool.has_value()) return R::Err("SDK animTool unavailable for isolated animation package verification");
  const fs::path toolDll = sdkRoot / fs::path(*sdk.tools.animTool);
  std::error_code ec;
  if (!fs::is_regular_file(toolDll, ec)) return R::Err("SDK animTool not found: " + toolDll.generic_string());

  const std::vector<std::string> args = {
      toolDll.generic_string(), "release-check", "--isolated-package", animPackageDir.generic_string()};
  const auto proc = detail::runChildProcess("dotnet", args, animPackageDir, {}, true);
  if (!proc.started) return R::Err("failed to launch Atlantis.Animation.Cli: " + proc.launchError);
  AnimCliResult res;
  res.ok = (proc.exitCode == 0);
  res.rawOutput = proc.output;
  res.diagnosticsArray = extractJsonArrayField(proc.output, "diagnostics");
  return R::Ok(std::move(res));
}

[[nodiscard]] bool isVfxAuthoringFileName(std::string_view fname) noexcept {
  return fname.ends_with(".vfx.json");
}

[[nodiscard]] bool isVfxTextureFileName(std::string_view fname) noexcept {
  const auto endsWithCaseInsensitive = [](std::string_view s, std::string_view suffix) noexcept {
    if (s.size() < suffix.size()) return false;
    const std::size_t off = s.size() - suffix.size();
    for (std::size_t i = 0U; i < suffix.size(); ++i) {
      const char c = s[off + i];
      const char lower = (c >= 'A' && c <= 'Z') ? static_cast<char>(c - 'A' + 'a') : c;
      if (lower != suffix[i]) return false;
    }
    return true;
  };
  return endsWithCaseInsensitive(fname, ".png") || endsWithCaseInsensitive(fname, ".atex");
}

[[nodiscard]] bool hasProjectVfxAssets(const fs::path& projectRoot) {
  std::error_code ec;
  const fs::path assetsDir = projectRoot / "assets";
  if (!fs::is_directory(assetsDir, ec)) return false;
  for (const auto& entry : fs::recursive_directory_iterator(assetsDir, ec)) {
    if (!entry.is_regular_file(ec)) continue;
    if (isVfxAuthoringFileName(entry.path().filename().string())) return true;
  }
  return false;
}

struct VfxCliResult {
  bool ok = true;
  bool cached = false;
  std::string diagnosticsArray = "[]";
  std::string rawOutput;
};

[[nodiscard]] atlantis::Result<VfxCliResult, std::string> runVfxCliCheck(
    const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& projectRoot) {
  using R = atlantis::Result<VfxCliResult, std::string>;
  if (!hasProjectVfxAssets(projectRoot)) return R::Ok(VfxCliResult{});
  if (!sdk.tools.vfxTool.has_value()) return R::Err("SDK vfxTool unavailable for VFX asset validation");
  const fs::path toolDll = sdkRoot / fs::path(*sdk.tools.vfxTool);
  std::error_code ec;
  if (!fs::is_regular_file(toolDll, ec)) return R::Err("SDK vfxTool not found: " + toolDll.generic_string());

  std::vector<std::string> args = {toolDll.generic_string(), "validate", "--dir", projectRoot.generic_string()};
  const fs::path catalogPath = projectRoot / "assets" / "asset_catalog.txt";
  if (fs::is_regular_file(catalogPath, ec)) {
    args.push_back("--catalog");
    args.push_back(catalogPath.generic_string());
  }
  const auto proc = detail::runChildProcess("dotnet", args, projectRoot, {}, true);
  if (!proc.started) return R::Err("failed to launch Atlantis.Vfx.Cli: " + proc.launchError);
  VfxCliResult res;
  res.ok = (proc.exitCode == 0);
  res.rawOutput = proc.output;
  res.diagnosticsArray = extractJsonArrayField(proc.output, "errors");
  return R::Ok(std::move(res));
}

[[nodiscard]] atlantis::Result<VfxCliResult, std::string> runVfxCliBuildPackage(
    const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& projectRoot,
    const fs::path& vfxOutDir, std::string_view tier = "desktop",
    const std::optional<fs::path>& cookedCatalog = std::nullopt,
    CookCacheMode cacheMode = CookCacheMode::FreshNoStamp) {
  using R = atlantis::Result<VfxCliResult, std::string>;
  if (!hasProjectVfxAssets(projectRoot)) return R::Ok(VfxCliResult{});
  if (!sdk.tools.vfxTool.has_value()) return R::Err("SDK vfxTool unavailable for VFX asset packaging");
  const fs::path toolDll = sdkRoot / fs::path(*sdk.tools.vfxTool);
  std::error_code ec;
  if (!fs::is_regular_file(toolDll, ec)) return R::Err("SDK vfxTool not found: " + toolDll.generic_string());

  std::string vfxStamp;
  if (cacheMode != CookCacheMode::FreshNoStamp) {
    vfxStamp = computeVfxCacheStamp(sdkRoot, sdk, projectRoot);
    if (cacheMode == CookCacheMode::Incremental && isVfxCacheFresh(vfxOutDir, vfxStamp)) {
      VfxCliResult cached;
      cached.ok = true;
      cached.cached = true;
      return R::Ok(std::move(cached));
    }
  }

  std::vector<std::string> args = {
      toolDll.generic_string(), "package",
      "--dir", projectRoot.generic_string(),
      "--out", vfxOutDir.generic_string(),
      "--tier", std::string(tier)};
  const fs::path catalogPath = projectRoot / "assets" / "asset_catalog.txt";
  if (fs::is_regular_file(catalogPath, ec)) {
    args.push_back("--catalog");
    args.push_back(catalogPath.generic_string());
  }
  if (cookedCatalog.has_value() && fs::is_regular_file(*cookedCatalog, ec)) {
    args.push_back("--cooked-catalog");
    args.push_back(cookedCatalog->generic_string());
  }
  const auto proc = detail::runChildProcess("dotnet", args, projectRoot, {}, true);
  if (!proc.started) return R::Err("failed to launch Atlantis.Vfx.Cli: " + proc.launchError);
  VfxCliResult res;
  res.ok = (proc.exitCode == 0);
  res.rawOutput = proc.output;
  res.diagnosticsArray = extractJsonArrayField(proc.output, "errors");
  if (res.ok && cacheMode != CookCacheMode::FreshNoStamp && !vfxStamp.empty()) {
    (void)writeFileText(vfxOutDir.parent_path() / ".atlantis_vfx_stamp", vfxStamp);
  }
  return R::Ok(std::move(res));
}

[[nodiscard]] atlantis::Result<VfxCliResult, std::string> runVfxCliIsolatedVerify(
    const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& vfxPackageDir,
    std::string_view tier = "desktop", const std::optional<fs::path>& cookedCatalog = std::nullopt) {
  using R = atlantis::Result<VfxCliResult, std::string>;
  if (!sdk.tools.vfxTool.has_value()) return R::Err("SDK vfxTool unavailable for isolated VFX package verification");
  const fs::path toolDll = sdkRoot / fs::path(*sdk.tools.vfxTool);
  std::error_code ec;
  if (!fs::is_regular_file(toolDll, ec)) return R::Err("SDK vfxTool not found: " + toolDll.generic_string());

  std::vector<std::string> args = {
      toolDll.generic_string(), "release-check",
      "--isolated-package", vfxPackageDir.generic_string(),
      "--tier", std::string(tier)};
  if (cookedCatalog.has_value() && fs::is_regular_file(*cookedCatalog, ec)) {
    args.push_back("--cooked-catalog");
    args.push_back(cookedCatalog->generic_string());
  }
  const auto proc = detail::runChildProcess("dotnet", args, vfxPackageDir, {}, true);
  if (!proc.started) return R::Err("failed to launch Atlantis.Vfx.Cli: " + proc.launchError);
  VfxCliResult res;
  res.ok = (proc.exitCode == 0);
  res.rawOutput = proc.output;
  res.diagnosticsArray = extractJsonArrayField(proc.output, "errors");
  return R::Ok(std::move(res));
}

[[nodiscard]] bool hasValidationOrRuntimeError(std::string_view output) noexcept {
  return output.find("[ERROR]") != std::string_view::npos ||
         output.find("Validation Error") != std::string_view::npos ||
         output.find("VUID-") != std::string_view::npos;
}

[[nodiscard]] atlantis::Result<std::monostate, std::string> copySdkShadersToPackage(
    const LoadedContext& ctx, const fs::path& dstShadersDir, std::optional<std::string_view> requiredGroup = std::nullopt) {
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
    if (requiredGroup.has_value()) {
      const bool match = std::any_of(entry.groups.begin(), entry.groups.end(),
                                     [&](const std::string& g) { return g == *requiredGroup; }) ||
                         (*requiredGroup == "android" && entry.vertexSpirv.starts_with("editor_ui/"));
      if (!match) continue;
    }
    if (!copyOne(entry.vertexSpirv) || !copyOne(entry.vertexReflection) || !copyOne(entry.fragmentSpirv) ||
        !copyOne(entry.fragmentReflection)) {
      return R::Err("failed to copy staged shader artifact into package");
    }
  }
  for (const auto& entry : loaded.value().computeEntries) {
    if (requiredGroup.has_value()) {
      const bool match = std::any_of(entry.groups.begin(), entry.groups.end(),
                                     [&](const std::string& g) { return g == *requiredGroup; });
      if (!match) continue;
    }
    if (!copyOne(entry.computeSpirv) || !copyOne(entry.computeReflection)) {
      return R::Err("failed to copy staged compute shader artifact into package");
    }
  }
  return R::Ok(std::monostate{});
}

[[nodiscard]] std::optional<fs::path> resolveAndroidSdkDir() {
  std::error_code ec;
  for (const char* var : {"ANDROID_HOME", "ANDROID_SDK_ROOT"}) {
    if (const auto env = detail::getEnvVar(var)) {
      fs::path p(*env);
      if (fs::is_directory(p / "platforms", ec)) return p;
    }
  }
  if (const auto localApp = detail::getEnvVar("LOCALAPPDATA")) {
    fs::path p = fs::path(*localApp) / "Android" / "Sdk";
    if (fs::is_directory(p / "platforms", ec)) return p;
  }
  return std::nullopt;
}

[[nodiscard]] std::string trimView(std::string_view s) {
  std::size_t a = 0;
  while (a < s.size() && std::isspace(static_cast<unsigned char>(s[a]))) ++a;
  std::size_t b = s.size();
  while (b > a && std::isspace(static_cast<unsigned char>(s[b - 1]))) --b;
  return std::string(s.substr(a, b - a));
}

[[nodiscard]] std::string formatFixed2(double ms) {
  std::ostringstream ss;
  ss << std::fixed << std::setprecision(2) << ms;
  return ss.str();
}

[[nodiscard]] std::string formatDiagnosticSummary(const ScriptDiagnostic& d) {
  std::ostringstream ss;
  if (!d.file.empty()) {
    ss << d.file;
    if (d.line > 0) {
      ss << '(' << d.line;
      if (d.column > 0) ss << ',' << d.column;
      ss << ')';
    }
    ss << ": ";
  }
  if (!d.code.empty()) ss << d.code << ": ";
  ss << d.message;
  return ss.str();
}

void appendDiagnosticsJson(std::ostream& out, const std::vector<ScriptDiagnostic>& diagnostics) {
  out << '[';
  for (std::size_t i = 0; i < diagnostics.size(); ++i) {
    if (i > 0) out << ',';
    const ScriptDiagnostic& d = diagnostics[i];
    out << "{\"kind\":\"" << jsonEscape(d.kind) << "\",\"severity\":\"" << jsonEscape(d.severity)
        << "\",\"code\":\"" << jsonEscape(d.code) << "\",\"message\":\"" << jsonEscape(d.message)
        << "\",\"file\":\"" << jsonEscape(d.file) << "\",\"line\":" << d.line
        << ",\"column\":" << d.column << ",\"raw\":\"" << jsonEscape(d.raw) << "\"}";
  }
  out << ']';
}

void writeIterationReportIfRequested(const ParsedCommand& command, const IterationTimingReport& report) {
  if (!command.iterationTimingJsonPath.has_value()) return;
  std::error_code ec;
  fs::path target = fs::absolute(*command.iterationTimingJsonPath, ec);
  if (ec) target = *command.iterationTimingJsonPath;
  fs::create_directories(target.parent_path(), ec);
  (void)writeFileText(target, serializeIterationReportJson(report));
}

}  // namespace

atlantis::Result<TextureCookOptions, std::string> resolveProjectTextureCookOptions(
    const pm::ProjectManifest& project, std::string_view targetPlatform,
    const std::optional<std::string>& cliTextureFormat, bool cliNoMipmaps) {
  using R = atlantis::Result<TextureCookOptions, std::string>;
  std::string platform = targetPlatform.empty() ? std::string(hostDesktopPlatform()) : std::string(targetPlatform);
  if (platform != "windows" && platform != "linux" && platform != "android" && platform != "macos" &&
      platform != "ios") {
    return R::Err("unsupported texture target platform: " + platform);
  }
  const std::string requested = cliTextureFormat.has_value() ? *cliTextureFormat : project.textureCompression;
  std::string resolved;
  if (requested == "none" || requested == "rgba8") {
    resolved = "rgba8";
  } else if (requested == "bc7") {
    resolved = "bc7";
  } else if (requested == "astc4x4") {
    resolved = "astc4x4";
  } else if (requested == "auto" || requested.empty()) {
    resolved = (platform == "windows" || platform == "linux") ? "bc7" : "astc4x4";
  } else {
    return R::Err("unsupported texture format: " + requested + " (expected auto|bc7|astc4x4|rgba8|none)");
  }
  const bool genMips = cliNoMipmaps ? false : project.generateMipmaps;
  return R::Ok(TextureCookOptions{.targetPlatform = std::move(platform),
                                  .resolvedFormat = std::move(resolved),
                                  .generateMipmaps = genMips});
}

std::string computeCookCacheStamp(const fs::path& projectRoot,
                                  const pm::ProjectManifest& project,
                                  const fs::path& sdkRoot,
                                  const pm::SdkManifest& sdk,
                                  const std::vector<CookStep>& steps,
                                  const TextureCookOptions& textureOptions) {
  std::ostringstream ss;
  ss << "cook_stamp_v2\n";
  ss << "sdk=" << pm::toString(sdk.engineVersion) << '\n';
  ss << "tex_platform=" << textureOptions.targetPlatform << '\n';
  ss << "tex_format=" << textureOptions.resolvedFormat << '\n';
  ss << "tex_mips=" << (textureOptions.generateMipmaps ? "on" : "off") << '\n';
  ss << "manifest=" << fileStampToken(projectRoot / "atlantis.project.json") << '\n';
  ss << "catalog=" << fileStampToken(projectRoot / fs::path(project.catalogSource)) << '\n';
  ss << "cooker=" << fileStampToken(sdkRoot / fs::path(sdk.tools.assetCooker)) << '\n';
  ss << "importer=" << fileStampToken(sdkRoot / fs::path(sdk.tools.gltfImporter)) << '\n';

  std::vector<const CookStep*> sorted;
  sorted.reserve(steps.size());
  for (const CookStep& s : steps) sorted.push_back(&s);
  std::sort(sorted.begin(), sorted.end(), [](const CookStep* a, const CookStep* b) {
    return std::tie(a->kind, a->rootToken, a->logicalPath) < std::tie(b->kind, b->rootToken, b->logicalPath);
  });

  for (const CookStep* step : sorted) {
    ss << "step=" << step->kind << '|' << step->rootToken << '|' << step->logicalPath << '|' << step->guid << '|'
       << step->colorSpace << '|' << fileStampToken(step->sourcePath) << '\n';
    if (step->kind == "texture" && step->logicalPath.ends_with(".texarray.txt")) {
      const std::string listText = readFileText(step->sourcePath);
      const fs::path parent = step->sourcePath.parent_path();
      std::istringstream iss(listText);
      for (std::string line; std::getline(iss, line);) {
        if (!line.empty() && line.back() == '\r') line.pop_back();
        const auto first = line.find_first_not_of(" \t");
        if (first == std::string::npos || line[first] == '#') continue;
        const auto last = line.find_last_not_of(" \t");
        const std::string sliceRel = line.substr(first, last - first + 1);
        const fs::path slicePath = fs::path(sliceRel).is_absolute() ? fs::path(sliceRel) : (parent / sliceRel);
        ss << "  slice=" << sliceRel << '|' << fileStampToken(slicePath) << '\n';
      }
    } else if (step->kind == "gltf_import") {
      const std::string gltfBytes = readFileText(step->sourcePath);
      if (auto uris = extractGltfOrGlbExternalUris(step->sourcePath, gltfBytes); uris.isOk()) {
        std::vector<std::string> sortedUris = uris.value();
        std::sort(sortedUris.begin(), sortedUris.end());
        const fs::path parent = step->sourcePath.parent_path();
        for (const std::string& u : sortedUris) {
          ss << "  uri=" << u << '|' << fileStampToken(parent / fs::path(u)) << '\n';
        }
      }
      for (const fs::path& animGltf : collectSiblingAnimAppendGltfs(step->sourcePath)) {
        ss << "  anim_append=" << animGltf.filename().generic_string() << '|' << fileStampToken(animGltf) << '\n';
      }
    }
  }
  return ss.str();
}

bool isCookCacheFresh(const fs::path& cookedOutDir, std::string_view expectedStamp) {
  std::error_code ec;
  const fs::path stampFile = cookedOutDir / ".atlantis_cook_stamp";
  const fs::path catalogFile = cookedOutDir / "asset_catalog.txt";
  if (!fs::is_regular_file(stampFile, ec) || !fs::is_regular_file(catalogFile, ec)) return false;
  if (readFileText(stampFile) != expectedStamp) return false;

  const std::string catText = readFileText(catalogFile);
  auto records = as::parseAssetCatalogRecords(catText);
  if (records.isErr() || records.value().empty()) return false;
  for (const as::AssetCatalogRecord& rec : records.value()) {
    if (!rec.artifact.empty() && !fs::is_regular_file(cookedOutDir / fs::path(rec.artifact), ec)) return false;
    if (!rec.metadata.empty() && !fs::is_regular_file(cookedOutDir / fs::path(rec.metadata), ec)) return false;
  }
  return true;
}

bool isNoRestoreEligible(const fs::path& projectRoot,
                         const pm::ProjectManifest& project,
                         const fs::path& sdkRoot) {
  std::error_code ec;
  const fs::path launcherAssets =
      (projectRoot / fs::path(project.gameplay.launcherProject)).parent_path() / "obj" / "project.assets.json";
  if (!fs::is_regular_file(launcherAssets, ec)) return false;
  auto oldest = fs::last_write_time(launcherAssets, ec);
  if (ec) return false;

  if (!project.gameplay.logicProject.empty()) {
    const fs::path logicAssets =
        (projectRoot / fs::path(project.gameplay.logicProject)).parent_path() / "obj" / "project.assets.json";
    if (!fs::is_regular_file(logicAssets, ec)) return false;
    const auto lt = fs::last_write_time(logicAssets, ec);
    if (ec) return false;
    if (lt < oldest) oldest = lt;
  }

  const auto isNewer = [&](const fs::path& p) -> bool {
    std::error_code tec;
    if (!fs::is_regular_file(p, tec)) return false;
    const auto t = fs::last_write_time(p, tec);
    return !tec && t > oldest;
  };

  if (isNewer(projectRoot / "atlantis.project.json")) return false;
  if (isNewer(sdkRoot / "sdk" / "dotnet" / "Atlantis.Sdk.props")) return false;
  if (isNewer(sdkRoot / "sdk" / "dotnet" / "Atlantis.Engine.dll")) return false;
  if (isNewer(sdkRoot / "sdk" / "dotnet" / "Atlantis.Engine.Generators.dll")) return false;
  if (isNewer(sdkRoot / "sdk" / "dotnet" / "Atlantis.Gameplay.dll")) return false;

  const fs::path srcDir = projectRoot / "src";
  if (fs::is_directory(srcDir, ec)) {
    for (fs::recursive_directory_iterator it(srcDir, ec), end; it != end && !ec; it.increment(ec)) {
      if (it->is_directory(ec)) {
        const std::string name = it->path().filename().generic_string();
        if (name == "bin" || name == "obj") it.disable_recursion_pending();
        continue;
      }
      const std::string ext = it->path().extension().generic_string();
      if ((ext == ".csproj" || ext == ".props" || ext == ".targets") && isNewer(it->path())) return false;
    }
  }
  return true;
}

std::string computeComponentsCacheStamp(const fs::path& sdkRoot,
                                        const pm::SdkManifest& sdk,
                                        const fs::path& projectRoot,
                                        const fs::path& cookedCatalog,
                                        const fs::path& schemaAssembly) {
  std::ostringstream ss;
  ss << "components_stamp_v1\n";
  ss << "catalog=" << fileStampToken(cookedCatalog) << '\n';
  ss << "cook_stamp=" << fileStampToken(cookedCatalog.parent_path() / ".atlantis_cook_stamp") << '\n';
  ss << "logic=" << schemaAssembly.generic_string() << '|' << fileStampToken(schemaAssembly) << '\n';
  if (sdk.tools.componentsTool.has_value()) {
    ss << "tool=" << fileStampToken(sdkRoot / fs::path(*sdk.tools.componentsTool)) << '\n';
  }
  std::error_code ec;
  const fs::path scenesDir = projectRoot / "gameplay" / "scenes";
  std::vector<std::string> names;
  if (fs::is_directory(scenesDir, ec)) {
    for (const auto& entry : fs::directory_iterator(scenesDir, ec)) {
      if (entry.is_regular_file(ec)) names.push_back(entry.path().filename().generic_string());
    }
  }
  std::sort(names.begin(), names.end());
  for (const std::string& name : names) {
    ss << "sidecar=" << name << '|' << fileStampToken(scenesDir / name) << '\n';
  }
  return ss.str();
}

bool isComponentsCacheFresh(const fs::path& projectRoot,
                            const fs::path& stageRoot,
                            const fs::path& manifestOut,
                            std::string_view expectedStamp) {
  std::error_code ec;
  const fs::path stampFile = manifestOut.parent_path() / ".atlantis_components_stamp";
  if (!fs::is_regular_file(manifestOut, ec) || !fs::is_regular_file(stampFile, ec)) return false;
  if (readFileText(stampFile) != expectedStamp) return false;

  const fs::path scenesDir = projectRoot / "gameplay" / "scenes";
  if (fs::is_directory(scenesDir, ec)) {
    for (const auto& entry : fs::directory_iterator(scenesDir, ec)) {
      if (!entry.is_regular_file(ec)) continue;
      const fs::path staged = stageRoot / "gameplay" / "scenes" / entry.path().filename();
      if (!fs::is_regular_file(staged, ec)) return false;
    }
  }
  return true;
}

std::string computeUiCacheStamp(const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& projectRoot) {
  std::ostringstream ss;
  ss << "ui_stamp_v1\n";
  ss << "engine=" << pm::toString(sdk.engineVersion) << '\n';
  if (sdk.tools.uiTool.has_value()) {
    ss << "tool=" << fileStampToken(sdkRoot / fs::path(*sdk.tools.uiTool)) << '\n';
  }
  std::error_code ec;
  const fs::path uiDir = projectRoot / "assets" / "ui";
  if (fs::is_directory(uiDir, ec)) {
    std::vector<fs::path> files;
    for (const auto& entry : fs::recursive_directory_iterator(uiDir, ec)) {
      if (entry.is_regular_file(ec)) files.push_back(entry.path());
    }
    std::sort(files.begin(), files.end());
    for (const fs::path& f : files) {
      ss << "ui=" << fs::relative(f, uiDir, ec).generic_string() << '|' << fileStampToken(f) << '\n';
    }
  }
  return ss.str();
}

bool isUiCacheFresh(const fs::path& uiOutDir, std::string_view expectedStamp) {
  std::error_code ec;
  const fs::path manifest = uiOutDir / "ui_package_manifest.json";
  const fs::path stampFile = uiOutDir.parent_path() / ".atlantis_ui_stamp";
  if (!fs::is_regular_file(manifest, ec) || !fs::is_regular_file(stampFile, ec)) return false;
  return readFileText(stampFile) == expectedStamp;
}

std::string computeAnimCacheStamp(const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& projectRoot) {
  std::ostringstream ss;
  ss << "anim_stamp_v1\n";
  ss << "engine=" << pm::toString(sdk.engineVersion) << '\n';
  if (sdk.tools.animTool.has_value()) {
    ss << "tool=" << fileStampToken(sdkRoot / fs::path(*sdk.tools.animTool)) << '\n';
  }
  std::error_code ec;
  const fs::path projManifest = projectRoot / "atlantis.project.json";
  if (fs::is_regular_file(projManifest, ec)) {
    ss << "manifest=" << fileStampToken(projManifest) << '\n';
  }
  std::vector<fs::path> files;
  for (const fs::path& dir : {projectRoot / "assets", projectRoot / "content",
                              projectRoot / ".atlantis" / "cooked" / "imports"}) {
    if (!fs::is_directory(dir, ec)) continue;
    for (const auto& entry : fs::recursive_directory_iterator(dir, ec)) {
      if (!entry.is_regular_file(ec)) continue;
      if (isAnimationCacheInputFileName(entry.path().filename().string())) {
        files.push_back(entry.path());
      }
    }
  }
  std::sort(files.begin(), files.end());
  for (const fs::path& f : files) {
    ss << "anim=" << fs::relative(f, projectRoot, ec).generic_string() << '|' << fileStampToken(f) << '\n';
  }
  return ss.str();
}

bool isAnimCacheFresh(const fs::path& animOutDir, std::string_view expectedStamp) {
  std::error_code ec;
  const fs::path manifest = animOutDir / "anim_package.manifest.json";
  const fs::path deps = animOutDir / "anim_dependencies.json";
  const fs::path stampFile = animOutDir.parent_path() / ".atlantis_anim_stamp";
  if (!fs::is_regular_file(manifest, ec) || !fs::is_regular_file(deps, ec) || !fs::is_regular_file(stampFile, ec)) {
    return false;
  }
  return readFileText(stampFile) == expectedStamp;
}

std::string computeVfxCacheStamp(const fs::path& sdkRoot, const pm::SdkManifest& sdk, const fs::path& projectRoot) {
  std::ostringstream ss;
  ss << "vfx_stamp_v2\n";
  ss << "engine=" << pm::toString(sdk.engineVersion) << '\n';
  if (sdk.tools.vfxTool.has_value()) {
    ss << "tool=" << fileStampToken(sdkRoot / fs::path(*sdk.tools.vfxTool)) << '\n';
  }
  std::error_code ec;
  const fs::path projManifest = projectRoot / "atlantis.project.json";
  if (fs::is_regular_file(projManifest, ec)) {
    ss << "manifest=" << fileStampToken(projManifest) << '\n';
  }
  const fs::path assetCatalog = projectRoot / "assets" / "asset_catalog.txt";
  if (fs::is_regular_file(assetCatalog, ec)) {
    ss << "catalog=" << fileStampToken(assetCatalog) << '\n';
  }
  std::vector<fs::path> files;
  for (const char* sub : {"assets", "content"}) {
    const fs::path dir = projectRoot / sub;
    if (!fs::is_directory(dir, ec)) continue;
    for (const auto& entry : fs::recursive_directory_iterator(dir, ec)) {
      if (!entry.is_regular_file(ec)) continue;
      if (isVfxAuthoringFileName(entry.path().filename().string())) {
        files.push_back(entry.path());
      }
    }
  }
  std::sort(files.begin(), files.end());
  for (const fs::path& f : files) {
    ss << "vfx=" << fs::relative(f, projectRoot, ec).generic_string() << '|' << fileStampToken(f) << '\n';
  }
  // Spec 0318 R4 / ADR 0352: Track .png and .atex texture assets under VFX/texture roots
  // so texture-only edits invalidate the incremental VFX package cache without letting
  // unrelated assets/ui/** PNG edits thrash VFX builds.
  std::vector<fs::path> texFiles;
  const std::array<fs::path, 4> texRoots = {
      projectRoot / "assets" / "vfx",
      projectRoot / "assets" / "textures",
      projectRoot / "content" / "vfx",
      projectRoot / "content" / "textures",
  };
  for (const fs::path& dir : texRoots) {
    if (!fs::is_directory(dir, ec)) continue;
    for (const auto& entry : fs::recursive_directory_iterator(dir, ec)) {
      if (!entry.is_regular_file(ec)) continue;
      if (isVfxTextureFileName(entry.path().filename().string())) {
        texFiles.push_back(entry.path());
      }
    }
  }
  std::sort(texFiles.begin(), texFiles.end());
  for (const fs::path& f : texFiles) {
    ss << "vfx_tex=" << fs::relative(f, projectRoot, ec).generic_string() << '|' << fileStampToken(f) << '\n';
  }
  return ss.str();
}

bool isVfxCacheFresh(const fs::path& vfxOutDir, std::string_view expectedStamp) {
  std::error_code ec;
  const fs::path manifest = vfxOutDir / "vfx_package.manifest.json";
  const fs::path deps = vfxOutDir / "vfx_dependencies.json";
  const fs::path stampFile = vfxOutDir.parent_path() / ".atlantis_vfx_stamp";
  if (!fs::is_regular_file(manifest, ec) || !fs::is_regular_file(deps, ec) || !fs::is_regular_file(stampFile, ec)) {
    return false;
  }
  return readFileText(stampFile) == expectedStamp;
}

std::optional<std::string> findForbiddenPublishedAuthoringBinary(const fs::path& rootDir) {
  std::error_code ec;
  if (!fs::is_directory(rootDir, ec)) return std::nullopt;
  for (const auto& entry : fs::recursive_directory_iterator(rootDir, ec)) {
    if (!entry.is_regular_file(ec)) continue;
    const std::string fname = entry.path().filename().string();
    if (fname.starts_with("Atlantis.Ui.Authoring") || fname.starts_with("Atlantis.Ui.Cli") ||
        fname.starts_with("Atlantis.Animation.Authoring") || fname.starts_with("Atlantis.Animation.Cli") ||
        fname.starts_with("Atlantis.Vfx.Authoring") || fname.starts_with("Atlantis.Vfx.Cli") ||
        fname.starts_with("Atlantis.PrototypeBridge") || fname.starts_with("Atlantis.Experiment.Authoring") ||
        fname.starts_with("Atlantis.Experiment.Cli") || fname.starts_with("Atlantis.WebExport.Authoring") ||
        fname.ends_with(".vfx.json")) {
      return fname;
    }
  }
  return std::nullopt;
}

namespace {

// Self-contained FIPS 180-4 SHA-256 accumulator for deterministic package content stamps (Spec 0373 R1).
class Sha256Hasher {
 public:
  void update(const std::uint8_t* data, std::size_t len) noexcept {
    totalBits_ += static_cast<std::uint64_t>(len) * 8ull;
    while (len > 0) {
      const std::size_t take = std::min(len, 64u - bufLen_);
      std::copy_n(data, take, buf_.data() + bufLen_);
      bufLen_ += take;
      data += take;
      len -= take;
      if (bufLen_ == 64u) {
        compress(buf_.data());
        bufLen_ = 0;
      }
    }
  }

  void update(std::string_view text) noexcept {
    update(reinterpret_cast<const std::uint8_t*>(text.data()), text.size());
  }

  [[nodiscard]] std::string finalHex() noexcept {
    buf_[bufLen_++] = 0x80u;
    if (bufLen_ > 56u) {
      std::fill(buf_.begin() + static_cast<std::ptrdiff_t>(bufLen_), buf_.end(), std::uint8_t{0});
      compress(buf_.data());
      bufLen_ = 0;
    }
    std::fill(buf_.begin() + static_cast<std::ptrdiff_t>(bufLen_), buf_.begin() + 56, std::uint8_t{0});
    for (int i = 0; i < 8; ++i) {
      buf_[56u + static_cast<std::size_t>(i)] = static_cast<std::uint8_t>((totalBits_ >> (56 - i * 8)) & 0xffu);
    }
    compress(buf_.data());
    static constexpr char kHex[] = "0123456789abcdef";
    std::string hex;
    hex.reserve(64);
    for (std::uint32_t word : h_) {
      for (int shift = 28; shift >= 0; shift -= 4) hex.push_back(kHex[(word >> shift) & 0xfu]);
    }
    return hex;
  }

 private:
  static constexpr std::uint32_t rotr(std::uint32_t x, unsigned n) noexcept { return (x >> n) | (x << (32u - n)); }

  void compress(const std::uint8_t* block) noexcept {
    static constexpr std::array<std::uint32_t, 64> kK = {
        0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
        0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
        0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
        0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
        0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
        0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
        0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
        0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u};
    std::array<std::uint32_t, 64> w{};
    for (std::size_t i = 0; i < 16; ++i) {
      w[i] = (static_cast<std::uint32_t>(block[i * 4]) << 24u) |
             (static_cast<std::uint32_t>(block[i * 4 + 1]) << 16u) |
             (static_cast<std::uint32_t>(block[i * 4 + 2]) << 8u) |
             static_cast<std::uint32_t>(block[i * 4 + 3]);
    }
    for (std::size_t i = 16; i < 64; ++i) {
      const std::uint32_t s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
      const std::uint32_t s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
      w[i] = w[i - 16] + s0 + w[i - 7] + s1;
    }
    auto [a, b, c, d, e, f, g, h] = h_;
    for (std::size_t i = 0; i < 64; ++i) {
      const std::uint32_t s1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
      const std::uint32_t ch = (e & f) ^ (~e & g);
      const std::uint32_t t1 = h + s1 + ch + kK[i] + w[i];
      const std::uint32_t s0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
      const std::uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
      const std::uint32_t t2 = s0 + maj;
      h = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
    }
    h_[0] += a; h_[1] += b; h_[2] += c; h_[3] += d; h_[4] += e; h_[5] += f; h_[6] += g; h_[7] += h;
  }

  std::array<std::uint32_t, 8> h_ = {0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au,
                                     0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u};
  std::array<std::uint8_t, 64> buf_{};
  std::size_t bufLen_ = 0;
  std::uint64_t totalBits_ = 0;
};

void appendRuntimeDataManifestJson(std::ostringstream& pkgJson,
                                   const std::vector<std::string>& stagedFiles,
                                   const std::string& contentSha256) {
  pkgJson << ",\n  \"contentSha256\": \"" << contentSha256 << "\"";
  pkgJson << ",\n  \"runtimeDataFiles\": [";
  for (std::size_t i = 0; i < stagedFiles.size(); ++i) {
    if (i > 0) pkgJson << ", ";
    pkgJson << '"' << jsonEscape(stagedFiles[i]) << '"';
  }
  pkgJson << ']';
}

}  // namespace

atlantis::Result<std::vector<std::string>, std::string> stageProjectRuntimeData(
    const fs::path& projectRoot,
    const pm::ProjectManifest& project,
    const fs::path& packageRoot) {
  using R = atlantis::Result<std::vector<std::string>, std::string>;
  std::error_code ec;
  std::set<std::string> staged;
  for (const std::string& rel : project.runtimeData) {
    const fs::path src = projectRoot / fs::path(rel);
    if (!fs::exists(src, ec)) return R::Err("missing runtimeData path: " + rel);
    if (fs::is_regular_file(src, ec)) {
      const fs::path dst = packageRoot / fs::path(rel);
      fs::create_directories(dst.parent_path(), ec);
      if (ec) return R::Err("failed creating parent directory for runtimeData: " + rel);
      fs::copy_file(src, dst, fs::copy_options::overwrite_existing, ec);
      if (ec) return R::Err("failed copying runtimeData file: " + rel);
      staged.insert(rel);
    } else if (fs::is_directory(src, ec)) {
      for (const auto& entry : fs::recursive_directory_iterator(src, ec)) {
        if (ec) return R::Err("failed iterating runtimeData directory: " + rel);
        if (!entry.is_regular_file(ec)) continue;
        const std::string childRel = fs::relative(entry.path(), projectRoot, ec).generic_string();
        if (ec || childRel.empty()) return R::Err("failed resolving runtimeData child path under: " + rel);
        const fs::path dst = packageRoot / fs::path(childRel);
        fs::create_directories(dst.parent_path(), ec);
        if (ec) return R::Err("failed creating directory for runtimeData child: " + childRel);
        fs::copy_file(entry.path(), dst, fs::copy_options::overwrite_existing, ec);
        if (ec) return R::Err("failed copying runtimeData child: " + childRel);
        staged.insert(childRel);
      }
    } else {
      return R::Err("unsupported runtimeData entry (must be file or directory): " + rel);
    }
  }
  return R::Ok(std::vector<std::string>(staged.begin(), staged.end()));
}

std::string computePackageContentSha256(const fs::path& packageRoot,
                                        const std::vector<std::string>& runtimeDataFiles) {
  std::error_code ec;
  std::set<std::string> relFiles;
  const auto collectDir = [&](const char* sub) {
    const fs::path dir = packageRoot / sub;
    if (!fs::is_directory(dir, ec)) return;
    for (const auto& entry : fs::recursive_directory_iterator(dir, ec)) {
      if (ec) break;
      if (!entry.is_regular_file(ec)) continue;
      const std::string rel = fs::relative(entry.path(), packageRoot, ec).generic_string();
      if (!ec && !rel.empty()) relFiles.insert(rel);
    }
  };
  collectDir("cooked");
  collectDir("shaders");
  collectDir("assets");
  collectDir("gameplay");
  if (fs::is_regular_file(packageRoot / "atlantis.project.json", ec)) {
    relFiles.insert("atlantis.project.json");
  }
  for (const std::string& rel : runtimeDataFiles) {
    if (fs::is_regular_file(packageRoot / fs::path(rel), ec)) relFiles.insert(rel);
  }

  Sha256Hasher hasher;
  hasher.update("atlantis.package_content_v1\n");
  for (const std::string& rel : relFiles) {
    hasher.update(rel);
    hasher.update(std::string_view("\0", 1));
    std::ifstream in(packageRoot / fs::path(rel), std::ios::binary);
    std::array<char, 8192> chunk{};
    while (in) {
      in.read(chunk.data(), static_cast<std::streamsize>(chunk.size()));
      const auto n = in.gcount();
      if (n > 0) hasher.update(reinterpret_cast<const std::uint8_t*>(chunk.data()), static_cast<std::size_t>(n));
    }
    hasher.update("\n");
  }
  return hasher.finalHex();
}

std::vector<ScriptDiagnostic> parseScriptDiagnostics(std::string_view rawOutput) {
  std::vector<ScriptDiagnostic> out;
  if (rawOutput.empty()) return out;

  std::vector<std::string> lines;
  std::size_t pos = 0;
  while (pos <= rawOutput.size()) {
    const std::size_t nl = rawOutput.find('\n', pos);
    const std::string_view slice = (nl == std::string_view::npos) ? rawOutput.substr(pos) : rawOutput.substr(pos, nl - pos);
    lines.push_back(trimView(slice));
    if (nl == std::string_view::npos) break;
    pos = nl + 1;
  }

  std::set<std::string> seenKeys;
  const auto pushUnique = [&](ScriptDiagnostic d) {
    if (out.size() >= 32) return;
    const std::string key = d.kind + '|' + d.severity + '|' + d.code + '|' + d.file + '|' +
                            std::to_string(d.line) + '|' + std::to_string(d.column) + '|' + d.message;
    if (seenKeys.insert(key).second) out.push_back(std::move(d));
  };

  for (std::size_t i = 0; i < lines.size(); ++i) {
    const std::string& line = lines[i];
    if (line.empty()) continue;

    // 1. MSBuild C# compiler diagnostic: "<file>(<line>,<col>): error|warning <CODE>: <msg> [proj]"
    const std::size_t errPos = line.find("): error ");
    const std::size_t warnPos = (errPos == std::string::npos) ? line.find("): warning ") : std::string::npos;
    const std::size_t marker = (errPos != std::string::npos) ? errPos : warnPos;
    if (marker != std::string::npos) {
      const bool isErr = (errPos != std::string::npos);
      const std::size_t openParen = line.rfind('(', marker);
      if (openParen != std::string::npos && openParen > 0) {
        const std::string file = trimView(std::string_view(line).substr(0, openParen));
        const std::string_view loc = std::string_view(line).substr(openParen + 1, marker - openParen - 1);
        int lineNum = 0;
        int colNum = 0;
        const std::size_t comma = loc.find(',');
        const bool okLoc = (comma == std::string_view::npos)
                               ? parsePositiveInt(loc, lineNum, 1)
                               : (parsePositiveInt(loc.substr(0, comma), lineNum, 1) &&
                                  parsePositiveInt(loc.substr(comma + 1), colNum, 1));
        if (okLoc) {
          const std::size_t codeStart = marker + (isErr ? 9 : 11);
          const std::size_t colon = line.find(':', codeStart);
          if (colon != std::string::npos && colon > codeStart) {
            std::string code = trimView(std::string_view(line).substr(codeStart, colon - codeStart));
            std::string msg = trimView(std::string_view(line).substr(colon + 1));
            if (!msg.empty() && msg.back() == ']') {
              const std::size_t br = msg.rfind(" [");
              if (br != std::string::npos) msg = trimView(std::string_view(msg).substr(0, br));
            }
            pushUnique(ScriptDiagnostic{"compiler", isErr ? "error" : "warning", std::move(code), std::move(msg), file,
                                        lineNum, colNum, line});
            continue;
          }
        }
      }
    }

    // 2. Atlantis.Engine / .NET unhandled runtime exception + first user stack frame ("in <file>:line <N>").
    const bool isRuntimeExc =
        line.find("[Atlantis] Unhandled exception") != std::string::npos ||
        line.find("Unhandled exception.") != std::string::npos ||
        (line.find("Exception:") != std::string::npos && !line.starts_with("at "));
    if (isRuntimeExc) {
      std::string code = "RuntimeException";
      std::string msg = line;
      const std::size_t excPos = line.find("Exception:");
      if (excPos != std::string::npos) {
        std::size_t typeStart = excPos;
        while (typeStart > 0) {
          const char c = line[typeStart - 1];
          const unsigned char u = static_cast<unsigned char>(c);
          if (std::isalnum(u) || c == '.' || c == '_') --typeStart;
          else break;
        }
        std::string fullType = line.substr(typeStart, excPos + 9 - typeStart);
        const std::size_t dot = fullType.rfind('.');
        code = (dot != std::string::npos && dot + 1 < fullType.size()) ? fullType.substr(dot + 1) : fullType;
        msg = trimView(std::string_view(line).substr(excPos + 10));
        if (msg.empty()) msg = fullType;
      }

      std::string frameFile;
      int frameLine = 0;
      for (std::size_t j = i + 1; j < lines.size() && j <= i + 14; ++j) {
        const std::string& fl = lines[j];
        const std::size_t inPos = fl.find(" in ");
        const std::size_t lineTag = (inPos != std::string::npos) ? fl.rfind(":line ") : std::string::npos;
        if (inPos == std::string::npos || lineTag == std::string::npos || lineTag <= inPos + 4) continue;
        int parsedLine = 0;
        if (!parsePositiveInt(std::string_view(fl).substr(lineTag + 6), parsedLine, 1)) continue;
        std::string candidateFile = trimView(std::string_view(fl).substr(inPos + 4, lineTag - (inPos + 4)));
        const bool isEngineFrame = candidateFile.find("Atlantis.Engine") != std::string::npos;
        if (frameFile.empty() || !isEngineFrame) {
          frameFile = std::move(candidateFile);
          frameLine = parsedLine;
          if (!isEngineFrame) break;
        }
      }
      pushUnique(ScriptDiagnostic{"runtime", "error", std::move(code), std::move(msg), std::move(frameFile), frameLine,
                                  0, line});
    }
  }
  return out;
}

std::string serializeIterationReportJson(const IterationTimingReport& report) {
  std::ostringstream ss;
  ss << "{\"schema\":\"atlantis.iteration_report/1\",\"command\":\"" << jsonEscape(report.command)
     << "\",\"ok\":" << (report.ok ? "true" : "false")
     << ",\"project\":\"" << jsonEscape(report.project)
     << "\",\"config\":\"" << jsonEscape(report.config)
     << "\",\"cookMs\":" << formatFixed2(report.cookMs)
     << ",\"buildMs\":" << formatFixed2(report.buildMs)
     << ",\"componentsMs\":" << formatFixed2(report.componentsMs)
     << ",\"uiMs\":" << formatFixed2(report.uiMs)
     << ",\"animMs\":" << formatFixed2(report.animMs)
     << ",\"vfxMs\":" << formatFixed2(report.vfxMs)
     << ",\"launchMs\":" << formatFixed2(report.launchMs)
     << ",\"totalMs\":" << formatFixed2(report.totalMs)
     << ",\"cookCached\":" << (report.cookCached ? "true" : "false")
     << ",\"buildCached\":" << (report.buildCached ? "true" : "false")
     << ",\"noRestoreUsed\":" << (report.noRestoreUsed ? "true" : "false")
     << ",\"componentsCached\":" << (report.componentsCached ? "true" : "false")
     << ",\"uiCached\":" << (report.uiCached ? "true" : "false")
     << ",\"animCached\":" << (report.animCached ? "true" : "false")
     << ",\"vfxCached\":" << (report.vfxCached ? "true" : "false")
     << ",\"diagnostics\":";
  appendDiagnosticsJson(ss, report.diagnostics);
  ss << "}\n";
  return ss.str();
}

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
         "        [--force-cook] [--texture-format auto|bc7|astc4x4|rgba8] [--no-mipmaps]\n"
         "        [--iteration-timing-json <path>] [--json]\n"
         "  run [--project <dir>] [--config Debug|Release] [--sdk <dir>]\n"
         "      [--max-frames <n>] [--remote-port <p>] [--session-file <path>]\n"
         "      [--record-replay <path> | --replay <path>] [--timing-json <path>]\n"
         "      [--profile-json <path>] [--trace-json <path>] [--fail-on-assertion]\n"
         "      [--iteration-timing-json <path>] [--save-dir <dir>] [--no-validation]\n"
         "      [--present-mode fifo|mailbox|immediate] [--skip-build] [--force-cook]\n"
         "  test [--project <dir>] [--config Debug|Release] [--sdk <dir>]\n"
         "       [--frames <n> | --replay <path>] [--timing-json <path>]\n"
         "       [--profile-json <path>] [--trace-json <path>] [--fail-on-assertion]\n"
         "       [--iteration-timing-json <path>] [--save-dir <dir>] [--no-validation]\n"
         "       [--present-mode fifo|mailbox|immediate] [--force-cook] [--json]\n"
         "  publish [--project <dir>] [--out <dir>] [--target windows|android] [--config Release|Debug]\n"
         "          [--sdk <dir>] [--self-contained]\n"
         "  import-gltf <file.gltf|file.glb> [--project <dir>] [--name <slug>] [--reimport] [--sdk <dir>] [--json]\n"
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
    if (args.size() < 2 || args[1].starts_with("--")) return R::Err("import-gltf requires <file.gltf|file.glb>");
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
    } else if (a == "--profile-json" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.profileJsonPath = fs::path(std::string(v.value()));
    } else if (a == "--trace-json" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.traceJsonPath = fs::path(std::string(v.value()));
    } else if (a == "--fail-on-assertion" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      cmd.failOnAssertion = true;
    } else if (a == "--iteration-timing-json" &&
               (cmd.kind == CommandKind::Build || cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.iterationTimingJsonPath = fs::path(std::string(v.value()));
    } else if (a == "--save-dir" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      cmd.saveDir = fs::path(std::string(v.value()));
    } else if (a == "--no-validation" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      cmd.noValidation = true;
    } else if (a == "--present-mode" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      std::string lower;
      lower.reserve(v.value().size());
      for (char c : v.value()) lower.push_back(static_cast<char>(std::tolower(static_cast<unsigned char>(c))));
      if (lower != "fifo" && lower != "mailbox" && lower != "immediate") {
        return R::Err("--present-mode must be fifo, mailbox, or immediate");
      }
      cmd.presentMode = std::move(lower);
    } else if (a == "--skip-build" && cmd.kind == CommandKind::Run) {
      cmd.skipBuild = true;
    } else if (a == "--force-cook" &&
               (cmd.kind == CommandKind::Build || cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      cmd.forceCook = true;
    } else if (a == "--texture-format" &&
               (cmd.kind == CommandKind::Build || cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test ||
                cmd.kind == CommandKind::Publish || cmd.kind == CommandKind::ImportGltf)) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      if (v.value() != "auto" && v.value() != "bc7" && v.value() != "astc4x4" && v.value() != "rgba8") {
        return R::Err("--texture-format must be auto, bc7, astc4x4, or rgba8");
      }
      cmd.textureFormat = std::string(v.value());
    } else if (a == "--no-mipmaps" &&
               (cmd.kind == CommandKind::Build || cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test ||
                cmd.kind == CommandKind::Publish || cmd.kind == CommandKind::ImportGltf)) {
      cmd.noMipmaps = true;
    } else if (a == "--json" &&
               (cmd.kind == CommandKind::Build || cmd.kind == CommandKind::Test || cmd.kind == CommandKind::ImportGltf ||
                cmd.kind == CommandKind::Check)) {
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
    } else if (a == "--target" && cmd.kind == CommandKind::Publish) {
      auto v = needValue(idx, a);
      if (v.isErr()) return R::Err(v.error());
      if (v.value() != "windows" && v.value() != "android") {
        return R::Err("--target must be windows or android");
      }
      cmd.publishTarget = std::string(v.value());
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

atlantis::Result<std::string, std::string> resolveStandaloneTextureColorSpace(
    std::string_view logicalPath, bool referencedAsColor, bool referencedAsData) {
  using R = atlantis::Result<std::string, std::string>;
  const fs::path p{std::string(logicalPath)};
  const std::string ext = toLowerAscii(p.extension().generic_string());
  if (ext == ".dds") return R::Ok(std::string{});
  if (ext == ".cube") return R::Ok(std::string("unorm"));

  std::string stem = toLowerAscii(p.stem().generic_string());
  if (stem.ends_with(".texarray")) stem.resize(stem.size() - 9u);
  if (stem.ends_with("_unorm") || stem.ends_with("_linear")) return R::Ok(std::string("unorm"));
  if (stem.ends_with("_srgb")) return R::Ok(std::string("srgb"));

  if (referencedAsColor && referencedAsData) {
    return R::Err("ambiguous texture color space for '" + std::string(logicalPath) +
                  "': referenced as both color and linear data without an explicit _srgb/_unorm suffix; "
                  "split into separate texture assets or add an explicit suffix");
  }
  if (referencedAsData) return R::Ok(std::string("unorm"));
  return R::Ok(std::string("srgb"));
}

atlantis::Result<std::string, std::string> extractGlbJsonChunk(std::string_view fileBytes) {
  using R = atlantis::Result<std::string, std::string>;
  constexpr std::size_t kMaxGlbImportBytes = 128u * 1024u * 1024u;
  if (fileBytes.size() < 20u) return R::Err("invalid GLB file: truncated header (< 20 bytes)");
  if (fileBytes.size() > kMaxGlbImportBytes) return R::Err("invalid GLB file: exceeds 128 MiB limit");
  if (fileBytes.substr(0, 4u) != "glTF") return R::Err("invalid GLB file: bad magic (expected 'glTF')");
  const std::uint32_t version = readU32Le(fileBytes, 4u);
  if (version != 2u) return R::Err("unsupported GLB version: " + std::to_string(version) + " (expected 2)");
  const std::uint32_t totalLength = readU32Le(fileBytes, 8u);
  if (static_cast<std::size_t>(totalLength) != fileBytes.size()) {
    return R::Err("invalid GLB file: header length mismatch");
  }
  const std::uint32_t chunk0Length = readU32Le(fileBytes, 12u);
  if (fileBytes.substr(16u, 4u) != "JSON") {
    return R::Err("invalid GLB file: chunk 0 is not JSON");
  }
  if (chunk0Length == 0u || static_cast<std::size_t>(chunk0Length) > fileBytes.size() - 20u) {
    return R::Err("invalid GLB file: JSON chunk out of bounds");
  }
  return R::Ok(std::string(fileBytes.substr(20u, static_cast<std::size_t>(chunk0Length))));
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

  // Pre-scan declared materials to infer standalone texture color vs linear data usage (Spec 0240 R2).
  std::set<as::AssetGuid> colorTexRefs;
  std::set<as::AssetGuid> dataTexRefs;
  for (const as::CatalogSourceEntry& entry : parsed.value().entries()) {
    if (entry.type != as::CatalogAssetType::Material) continue;
    const fs::path matPath =
        (entry.root == as::CatalogRoot::Content ? contentRoot : assetsRoot) / fs::path(entry.path);
    std::error_code mec;
    if (!fs::is_regular_file(matPath, mec)) continue;
    const std::string matText = readFileText(matPath);
    auto parsedMat = as::parseMaterialSource(matText);
    if (parsedMat.isErr()) continue;
    const as::ParsedMaterialSource& mat = parsedMat.value();
    if (mat.kind == as::MaterialKind::PbrTerrainSplat) {
      if (mat.textureAsset != as::AssetGuid{}) dataTexRefs.insert(mat.textureAsset);
      if (mat.macroTintMapAsset.has_value()) colorTexRefs.insert(*mat.macroTintMapAsset);
      if (mat.layerAlbedoHeightAtlasAsset.has_value()) colorTexRefs.insert(*mat.layerAlbedoHeightAtlasAsset);
      if (mat.layerNormalAtlasAsset.has_value()) dataTexRefs.insert(*mat.layerNormalAtlasAsset);
      if (mat.layerArmAtlasAsset.has_value()) dataTexRefs.insert(*mat.layerArmAtlasAsset);
    } else if (mat.kind == as::MaterialKind::PbrTerrainSplatArray) {
      if (mat.textureAsset != as::AssetGuid{}) dataTexRefs.insert(mat.textureAsset);
      if (mat.splatWeightMap1Asset.has_value()) dataTexRefs.insert(*mat.splatWeightMap1Asset);
      if (mat.macroTintMapAsset.has_value()) colorTexRefs.insert(*mat.macroTintMapAsset);
      if (mat.layerAlbedoHeightArrayAsset.has_value()) colorTexRefs.insert(*mat.layerAlbedoHeightArrayAsset);
      if (mat.layerNormalArrayAsset.has_value()) dataTexRefs.insert(*mat.layerNormalArrayAsset);
      if (mat.layerArmArrayAsset.has_value()) dataTexRefs.insert(*mat.layerArmArrayAsset);
    } else {
      if (mat.textureAsset != as::AssetGuid{}) colorTexRefs.insert(mat.textureAsset);
      if (mat.emissiveTextureAsset.has_value()) colorTexRefs.insert(*mat.emissiveTextureAsset);
      if (mat.normalMapAsset.has_value()) dataTexRefs.insert(*mat.normalMapAsset);
      if (mat.metallicRoughnessMapAsset.has_value()) dataTexRefs.insert(*mat.metallicRoughnessMapAsset);
      if (mat.occlusionMapAsset.has_value()) dataTexRefs.insert(*mat.occlusionMapAsset);
    }
  }

  std::vector<CookStep> steps;
  steps.reserve(parsed.value().entries().size());
  for (const as::CatalogSourceEntry& entry : parsed.value().entries()) {
    const fs::path source =
        (entry.root == as::CatalogRoot::Content ? contentRoot : assetsRoot) / fs::path(entry.path);
    std::error_code ec;
    if (!fs::is_regular_file(source, ec)) {
      return R::Err("declared asset source file missing: " + source.generic_string());
    }
    std::string colorSpace;
    if (entry.type == as::CatalogAssetType::Texture) {
      auto cs = resolveStandaloneTextureColorSpace(
          entry.path, colorTexRefs.contains(entry.guid), dataTexRefs.contains(entry.guid));
      if (cs.isErr()) return R::Err(cs.error());
      colorSpace = std::move(cs.value());
    }
    steps.push_back(CookStep{std::string(as::toString(entry.type)), std::string(as::toString(entry.root)), entry.path,
                             source, as::toString(entry.guid), std::move(colorSpace)});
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

    // Validate optional assets/ui/ project documents via SDK-staged Atlantis.Ui.Cli (Spec 0245 R4).
    bool uiHealthy = true;
    std::string uiDiagArr = "[]";
    std::string uiRawOutput;
    const bool hasUi = hasProjectUiAssets(projectRoot);
    if (hasUi) {
      if (sdkRootOpt.isErr()) {
        err << "atlantis_project: assets/ui found, but SDK could not be resolved (" << sdkRootOpt.error() << ")\n";
        return kExitCommandFailed;
      }
      auto sdkMan = pm::loadSdkManifest(sdkRootOpt.value() / "sdk_manifest.json");
      if (sdkMan.isErr() || !sdkMan.value().tools.uiTool.has_value()) {
        err << "atlantis_project: SDK uiTool unavailable for assets/ui validation\n";
        return kExitCommandFailed;
      }
      auto uiRes = runUiCliCheck(sdkRootOpt.value(), sdkMan.value(), projectRoot);
      if (uiRes.isErr()) {
        err << "atlantis_project: UI check failed: " << uiRes.error() << '\n';
        return kExitCommandFailed;
      }
      uiHealthy = uiRes.value().ok;
      uiDiagArr = uiRes.value().diagnosticsArray;
      uiRawOutput = uiRes.value().rawOutput;
    }

    // Validate optional animation authoring documents via SDK-staged Atlantis.Animation.Cli (Spec 0305 / ADR 0339).
    bool animHealthy = true;
    std::string animDiagArr = "[]";
    std::string animRawOutput;
    const bool hasAnim = hasProjectAnimationAssets(projectRoot);
    if (hasAnim) {
      if (sdkRootOpt.isErr()) {
        err << "atlantis_project: animation assets found, but SDK could not be resolved (" << sdkRootOpt.error() << ")\n";
        return kExitCommandFailed;
      }
      auto sdkMan = pm::loadSdkManifest(sdkRootOpt.value() / "sdk_manifest.json");
      if (sdkMan.isErr() || !sdkMan.value().tools.animTool.has_value()) {
        err << "atlantis_project: SDK animTool unavailable for animation asset validation\n";
        return kExitCommandFailed;
      }
      auto animRes = runAnimCliCheck(sdkRootOpt.value(), sdkMan.value(), projectRoot);
      if (animRes.isErr()) {
        err << "atlantis_project: animation check failed: " << animRes.error() << '\n';
        return kExitCommandFailed;
      }
      animHealthy = animRes.value().ok;
      animDiagArr = animRes.value().diagnosticsArray;
      animRawOutput = animRes.value().rawOutput;
    }

    // Validate optional VFX authoring documents via SDK-staged Atlantis.Vfx.Cli (Spec 0310 / ADR 0344).
    bool vfxHealthy = true;
    std::string vfxDiagArr = "[]";
    std::string vfxRawOutput;
    const bool hasVfx = hasProjectVfxAssets(projectRoot);
    if (hasVfx) {
      if (sdkRootOpt.isErr()) {
        err << "atlantis_project: VFX assets found, but SDK could not be resolved (" << sdkRootOpt.error() << ")\n";
        return kExitCommandFailed;
      }
      auto sdkMan = pm::loadSdkManifest(sdkRootOpt.value() / "sdk_manifest.json");
      if (sdkMan.isErr() || !sdkMan.value().tools.vfxTool.has_value()) {
        err << "atlantis_project: SDK vfxTool unavailable for VFX asset validation\n";
        return kExitCommandFailed;
      }
      auto vfxRes = runVfxCliCheck(sdkRootOpt.value(), sdkMan.value(), projectRoot);
      if (vfxRes.isErr()) {
        err << "atlantis_project: VFX check failed: " << vfxRes.error() << '\n';
        return kExitCommandFailed;
      }
      vfxHealthy = vfxRes.value().ok;
      vfxDiagArr = vfxRes.value().diagnosticsArray;
      vfxRawOutput = vfxRes.value().rawOutput;
    }

    const bool overallHealthy = report.healthy() && componentsHealthy && uiHealthy && animHealthy && vfxHealthy;
    if (command.json) {
      std::string diagJson = pm::serializeDiagnosticsJson(
          report, impactView, impactPtr, componentsHealthy && uiHealthy && animHealthy && vfxHealthy,
          compDiagArr.has_value() ? std::optional<std::string_view>(*compDiagArr) : std::nullopt,
          compImpactArr.has_value() ? std::optional<std::string_view>(*compImpactArr) : std::nullopt);
      if ((hasUi || hasAnim || hasVfx) && diagJson.size() >= 2 && diagJson.rfind("}\n") == diagJson.size() - 2) {
        diagJson.resize(diagJson.size() - 2);
        if (hasUi) {
          diagJson += ",\"uiHealthy\":";
          diagJson += (uiHealthy ? "true" : "false");
          diagJson += ",\"uiDiagnostics\":";
          diagJson += uiDiagArr;
        }
        if (hasAnim) {
          diagJson += ",\"animHealthy\":";
          diagJson += (animHealthy ? "true" : "false");
          diagJson += ",\"animDiagnostics\":";
          diagJson += animDiagArr;
        }
        if (hasVfx) {
          diagJson += ",\"vfxHealthy\":";
          diagJson += (vfxHealthy ? "true" : "false");
          diagJson += ",\"vfxDiagnostics\":";
          diagJson += vfxDiagArr;
        }
        diagJson += "}\n";
      }
      out << diagJson;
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
        if (!uiHealthy) {
          out << "[ERROR] ui-diagnostics: " << (!uiDiagArr.empty() ? uiDiagArr : uiRawOutput) << '\n';
        }
        if (!animHealthy) {
          out << "[ERROR] anim-diagnostics: " << (!animDiagArr.empty() ? animDiagArr : animRawOutput) << '\n';
        }
        if (!vfxHealthy) {
          out << "[ERROR] vfx-diagnostics: " << (!vfxDiagArr.empty() ? vfxDiagArr : vfxRawOutput) << '\n';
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
    const std::string gltfBytes = readFileText(srcGltf);
    if (gltfBytes.empty()) {
      err << "atlantis_project: glTF/GLB source file is unreadable or empty: " << srcGltf.generic_string() << '\n';
      return kExitUsageOrConfigError;
    }
    auto urisRes = extractGltfOrGlbExternalUris(srcGltf, gltfBytes);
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
      const std::string existingExt = toLowerAscii(fs::path(entries[*existingIdx].path).extension().generic_string());
      const std::string incomingExt = toLowerAscii(srcGltf.extension().generic_string());
      if (existingExt != incomingExt) {
        err << "atlantis_project: --reimport format mismatch: existing entry is '" << entries[*existingIdx].path
            << "', incoming file is '" << srcGltf.filename().generic_string() << "'\n";
        return kExitUsageOrConfigError;
      }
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

    auto texOpts = resolveProjectTextureCookOptions(ctx.project, hostDesktopPlatform(), command.textureFormat,
                                                    command.noMipmaps);
    if (texOpts.isErr()) {
      err << "atlantis_project: " << texOpts.error() << '\n';
      return kExitUsageOrConfigError;
    }
    std::string cookLog;
    auto cooked =
        cookProjectAssets(ctx, cookedDir, command.json, cookLog, CookCacheMode::ForceRecookAndStamp, texOpts.value());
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
    const auto totalStart = Clock::now();
    IterationTimingReport report;
    report.command = "build";
    report.project = ctx.project.name;
    report.config = command.config;

    const auto finishBuild = [&](bool ok, std::size_t assetCount, const std::string& errMsg) -> int {
      report.ok = ok;
      report.totalMs = elapsedMs(totalStart);
      if (!ok && report.diagnostics.empty() && !errMsg.empty()) {
        report.diagnostics.push_back(ScriptDiagnostic{"tool", "error", "BUILD", errMsg, "", 0, 0, errMsg});
      }
      writeIterationReportIfRequested(command, report);
      if (command.json) {
        out << serializeIterationReportJson(report);
      } else if (ok) {
        out << "Built '" << ctx.project.name << "' (" << command.config << ", " << assetCount << " asset(s)"
            << (report.cookCached ? ", cook cached" : "")
            << (report.buildCached ? ", csharp cached" : (report.noRestoreUsed ? ", --no-restore" : ""))
            << (report.componentsCached ? ", components cached" : "") << ", " << formatFixed2(report.totalMs) << " ms)\n";
      } else if (!errMsg.empty()) {
        err << "atlantis_project: " << errMsg << '\n';
      }
      return ok ? kExitOk : kExitCommandFailed;
    };

    auto texOpts = resolveProjectTextureCookOptions(ctx.project, hostDesktopPlatform(), command.textureFormat,
                                                    command.noMipmaps);
    if (texOpts.isErr()) return finishBuild(false, 0, texOpts.error());
    std::string cookLog;
    const fs::path cookedDir = ctx.projectRoot / fs::path(ctx.project.cookedDir);
    const CookCacheMode cacheMode =
        command.forceCook ? CookCacheMode::ForceRecookAndStamp : CookCacheMode::Incremental;
    const auto cookStart = Clock::now();
    auto cooked = cookProjectAssets(ctx, cookedDir, command.json, cookLog, cacheMode, texOpts.value());
    report.cookMs = elapsedMs(cookStart);
    if (cooked.isErr()) return finishBuild(false, 0, cooked.error());
    report.cookCached = cooked.value().cached;

    const auto buildStart = Clock::now();
    if (isManagedProjectUpToDate(ctx, command.config)) {
      report.buildCached = true;
      report.buildMs = elapsedMs(buildStart);
    } else {
      std::string buildLog;
      auto built = buildManagedProject(ctx, command.config, command.json, buildLog, command.json ? nullptr : &out);
      report.buildMs = elapsedMs(buildStart);
      auto parsedDiags = parseScriptDiagnostics(buildLog);
      report.diagnostics.insert(report.diagnostics.end(), parsedDiags.begin(), parsedDiags.end());
      if (built.isErr()) {
        std::string msg = built.error();
        if (!parsedDiags.empty()) msg += " -- " + formatDiagnosticSummary(parsedDiags.front());
        return finishBuild(false, cooked.value().assetCount, msg);
      }
      report.noRestoreUsed = built.value();
    }

    const auto compStart = Clock::now();
    const fs::path stageRoot = cookedDir.parent_path();
    const fs::path logicDll = findBuiltGameLogicDll(ctx.projectRoot, ctx.project, command.config);
    auto compRes = runComponentsCliValidate(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, ctx.project,
                                            cookedDir / "asset_catalog.txt", logicDll, stageRoot,
                                            cookedDir / "scene_components_manifest.json", std::nullopt,
                                            cacheMode);
    report.componentsMs = elapsedMs(compStart);
    if (compRes.isErr() || !compRes.value().ok) {
      const std::string detail = compRes.isErr() ? compRes.error() : compRes.value().diagnosticsArray;
      report.diagnostics.push_back(ScriptDiagnostic{"component", "error", "GSC", detail, "", 0, 0, detail});
      return finishBuild(false, cooked.value().assetCount, "component validation failed: " + detail);
    }
    report.componentsCached = compRes.value().cached;
    if (auto physRes = runPhysicsShapesCook(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, stageRoot, cookedDir, cacheMode);
        physRes.isErr()) {
      report.diagnostics.push_back(ScriptDiagnostic{"physics", "error", "PHYS", physRes.error(), "", 0, 0, physRes.error()});
      return finishBuild(false, cooked.value().assetCount, physRes.error());
    }

    if (hasProjectUiAssets(ctx.projectRoot)) {
      const auto uiStart = Clock::now();
      auto uiRes = runUiCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, cookedDir / "ui_package", cacheMode);
      report.uiMs = elapsedMs(uiStart);
      if (uiRes.isErr() || !uiRes.value().ok) {
        const std::string detail = uiRes.isErr() ? uiRes.error() : uiRes.value().diagnosticsArray;
        report.diagnostics.push_back(ScriptDiagnostic{"ui", "error", "UI", detail, "", 0, 0, detail});
        return finishBuild(false, cooked.value().assetCount, "UI validation/packaging failed: " + detail);
      }
      report.uiCached = uiRes.value().cached;
    }
    if (hasProjectAnimationAssets(ctx.projectRoot)) {
      const auto animStart = Clock::now();
      auto animRes = runAnimCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, cookedDir / "anim_package",
                                            cookedDir, cacheMode);
      report.animMs = elapsedMs(animStart);
      if (animRes.isErr() || !animRes.value().ok) {
        const std::string detail = animRes.isErr() ? animRes.error() : animRes.value().diagnosticsArray;
        report.diagnostics.push_back(ScriptDiagnostic{"anim", "error", "ANIM", detail, "", 0, 0, detail});
        return finishBuild(false, cooked.value().assetCount, "animation validation/packaging failed: " + detail);
      }
      report.animCached = animRes.value().cached;
    }
    if (hasProjectVfxAssets(ctx.projectRoot)) {
      const auto vfxStart = Clock::now();
      auto vfxRes = runVfxCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, cookedDir / "vfx_package",
                                          "desktop", cookedDir / "asset_catalog.txt", cacheMode);
      report.vfxMs = elapsedMs(vfxStart);
      if (vfxRes.isErr() || !vfxRes.value().ok) {
        const std::string detail = vfxRes.isErr() ? vfxRes.error() : vfxRes.value().diagnosticsArray;
        report.diagnostics.push_back(ScriptDiagnostic{"vfx", "error", "VFX", detail, "", 0, 0, detail});
        return finishBuild(false, cooked.value().assetCount, "VFX validation/packaging failed: " + detail);
      }
      report.vfxCached = vfxRes.value().cached;
    }
    return finishBuild(true, cooked.value().assetCount, "");
  }

  if (command.kind == CommandKind::Run) {
    const auto totalStart = Clock::now();
    IterationTimingReport report;
    report.command = "run";
    report.project = ctx.project.name;
    report.config = command.config;

    const CookCacheMode cacheMode =
        command.forceCook ? CookCacheMode::ForceRecookAndStamp : CookCacheMode::Incremental;
    const fs::path cookedDir = ctx.projectRoot / fs::path(ctx.project.cookedDir);
    if (!command.skipBuild) {
      auto texOpts = resolveProjectTextureCookOptions(ctx.project, hostDesktopPlatform(), command.textureFormat,
                                                      command.noMipmaps);
      if (texOpts.isErr()) {
        err << "atlantis_project: " << texOpts.error() << '\n';
        return kExitUsageOrConfigError;
      }
      std::string cookLog;
      const auto cookStart = Clock::now();
      auto cooked = cookProjectAssets(ctx, cookedDir, false, cookLog, cacheMode, texOpts.value());
      report.cookMs = elapsedMs(cookStart);
      if (cooked.isErr()) {
        report.totalMs = elapsedMs(totalStart);
        report.diagnostics.push_back(ScriptDiagnostic{"tool", "error", "COOK", cooked.error(), "", 0, 0, cooked.error()});
        writeIterationReportIfRequested(command, report);
        err << "atlantis_project: " << cooked.error() << '\n';
        return kExitCommandFailed;
      }
      report.cookCached = cooked.value().cached;

      const auto buildStart = Clock::now();
      if (isManagedProjectUpToDate(ctx, command.config)) {
        report.buildCached = true;
        report.buildMs = elapsedMs(buildStart);
      } else {
        std::string buildLog;
        auto built = buildManagedProject(ctx, command.config, false, buildLog, &out);
        report.buildMs = elapsedMs(buildStart);
        auto parsedDiags = parseScriptDiagnostics(buildLog);
        report.diagnostics.insert(report.diagnostics.end(), parsedDiags.begin(), parsedDiags.end());
        if (built.isErr()) {
          report.totalMs = elapsedMs(totalStart);
          writeIterationReportIfRequested(command, report);
          err << "atlantis_project: " << built.error() << '\n';
          return kExitCommandFailed;
        }
        report.noRestoreUsed = built.value();
      }
    }
    if (!command.skipBuild || hasProjectComponentSidecars(ctx.projectRoot)) {
      const auto compStart = Clock::now();
      const fs::path stageRoot = cookedDir.parent_path();
      const fs::path logicDll = findBuiltGameLogicDll(ctx.projectRoot, ctx.project, command.config);
      auto compRes = runComponentsCliValidate(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, ctx.project,
                                              cookedDir / "asset_catalog.txt", logicDll, stageRoot,
                                              cookedDir / "scene_components_manifest.json", std::nullopt,
                                              cacheMode);
      report.componentsMs = elapsedMs(compStart);
      if (compRes.isErr() || !compRes.value().ok) {
        const std::string detail = compRes.isErr() ? compRes.error() : compRes.value().diagnosticsArray;
        report.totalMs = elapsedMs(totalStart);
        report.diagnostics.push_back(ScriptDiagnostic{"component", "error", "GSC", detail, "", 0, 0, detail});
        writeIterationReportIfRequested(command, report);
        err << "atlantis_project: component validation failed: " << detail << '\n';
        return kExitCommandFailed;
      }
      report.componentsCached = compRes.value().cached;
      if (auto physRes = runPhysicsShapesCook(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, stageRoot, cookedDir, cacheMode);
          physRes.isErr()) {
        report.totalMs = elapsedMs(totalStart);
        report.diagnostics.push_back(ScriptDiagnostic{"physics", "error", "PHYS", physRes.error(), "", 0, 0, physRes.error()});
        writeIterationReportIfRequested(command, report);
        err << "atlantis_project: " << physRes.error() << '\n';
        return kExitCommandFailed;
      }
    }
    if (!command.skipBuild && hasProjectUiAssets(ctx.projectRoot)) {
      const auto uiStart = Clock::now();
      auto uiRes = runUiCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, cookedDir / "ui_package", cacheMode);
      report.uiMs = elapsedMs(uiStart);
      if (uiRes.isErr() || !uiRes.value().ok) {
        const std::string detail = uiRes.isErr() ? uiRes.error() : uiRes.value().diagnosticsArray;
        report.totalMs = elapsedMs(totalStart);
        report.diagnostics.push_back(ScriptDiagnostic{"ui", "error", "UI", detail, "", 0, 0, detail});
        writeIterationReportIfRequested(command, report);
        err << "atlantis_project: UI validation/packaging failed: " << detail << '\n';
        return kExitCommandFailed;
      }
      report.uiCached = uiRes.value().cached;
    }
    if (!command.skipBuild && hasProjectAnimationAssets(ctx.projectRoot)) {
      const auto animStart = Clock::now();
      auto animRes = runAnimCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, cookedDir / "anim_package",
                                            cookedDir, cacheMode);
      report.animMs = elapsedMs(animStart);
      if (animRes.isErr() || !animRes.value().ok) {
        const std::string detail = animRes.isErr() ? animRes.error() : animRes.value().diagnosticsArray;
        report.totalMs = elapsedMs(totalStart);
        report.diagnostics.push_back(ScriptDiagnostic{"anim", "error", "ANIM", detail, "", 0, 0, detail});
        writeIterationReportIfRequested(command, report);
        err << "atlantis_project: animation validation/packaging failed: " << detail << '\n';
        return kExitCommandFailed;
      }
      report.animCached = animRes.value().cached;
    }
    if (!command.skipBuild && hasProjectVfxAssets(ctx.projectRoot)) {
      const auto vfxStart = Clock::now();
      auto vfxRes = runVfxCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, cookedDir / "vfx_package",
                                          "desktop", cookedDir / "asset_catalog.txt", cacheMode);
      report.vfxMs = elapsedMs(vfxStart);
      if (vfxRes.isErr() || !vfxRes.value().ok) {
        const std::string detail = vfxRes.isErr() ? vfxRes.error() : vfxRes.value().diagnosticsArray;
        report.totalMs = elapsedMs(totalStart);
        report.diagnostics.push_back(ScriptDiagnostic{"vfx", "error", "VFX", detail, "", 0, 0, detail});
        writeIterationReportIfRequested(command, report);
        err << "atlantis_project: VFX validation/packaging failed: " << detail << '\n';
        return kExitCommandFailed;
      }
      report.vfxCached = vfxRes.value().cached;
    }

    const fs::path exe = builtExecutablePath(ctx, command.config);
    std::error_code ec;
    if (!fs::is_regular_file(exe, ec)) {
      report.totalMs = elapsedMs(totalStart);
      writeIterationReportIfRequested(command, report);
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
    if (command.profileJsonPath.has_value()) {
      runArgs.push_back("--profile-json");
      runArgs.push_back(fs::absolute(*command.profileJsonPath, ec).generic_string());
    }
    if (command.traceJsonPath.has_value()) {
      runArgs.push_back("--trace-json");
      runArgs.push_back(fs::absolute(*command.traceJsonPath, ec).generic_string());
    }
    if (command.failOnAssertion) runArgs.push_back("--fail-on-assertion");
    if (command.saveDir.has_value()) {
      runArgs.push_back("--save-dir");
      runArgs.push_back(fs::absolute(*command.saveDir, ec).generic_string());
    }
    if (command.noValidation) runArgs.push_back("--no-validation");
    if (command.presentMode.has_value()) {
      runArgs.push_back("--present-mode");
      runArgs.push_back(*command.presentMode);
    }

    const std::vector<std::pair<std::string, std::string>> env = {{"ATLANTIS_SDK_ROOT", ctx.sdkRoot.string()}};
    const auto launchStart = Clock::now();
    const auto proc = detail::runChildProcess(exe, runArgs, ctx.projectRoot, env, false);
    report.launchMs = elapsedMs(launchStart);
    report.totalMs = elapsedMs(totalStart);
    report.ok = proc.started && proc.exitCode == 0;
    writeIterationReportIfRequested(command, report);
    if (!proc.started) {
      err << "atlantis_project: " << proc.launchError << '\n';
      return kExitCommandFailed;
    }
    return proc.exitCode;
  }

  if (command.kind == CommandKind::Test) {
    const auto totalStart = Clock::now();
    IterationTimingReport report;
    report.command = "test";
    report.project = ctx.project.name;
    report.config = command.config;

    struct Stage {
      std::string name;
      bool passed = false;
      std::string detail;
    };
    std::vector<Stage> stages;
    bool allOk = true;

    const auto emitSummary = [&]() {
      report.ok = allOk;
      report.totalMs = elapsedMs(totalStart);
      writeIterationReportIfRequested(command, report);
      if (command.json) {
        out << "{\"ok\":" << (allOk ? "true" : "false") << ",\"project\":\"" << jsonEscape(ctx.project.name)
            << "\",\"stages\":[";
        for (std::size_t i = 0; i < stages.size(); ++i) {
          if (i > 0) out << ',';
          out << "{\"name\":\"" << jsonEscape(stages[i].name)
              << "\",\"passed\":" << (stages[i].passed ? "true" : "false") << ",\"detail\":\""
              << jsonEscape(stages[i].detail) << "\"}";
        }
        out << "],\"timing\":{\"cookMs\":" << formatFixed2(report.cookMs)
            << ",\"buildMs\":" << formatFixed2(report.buildMs)
            << ",\"componentsMs\":" << formatFixed2(report.componentsMs)
            << ",\"launchMs\":" << formatFixed2(report.launchMs)
            << ",\"totalMs\":" << formatFixed2(report.totalMs)
            << ",\"cookCached\":" << (report.cookCached ? "true" : "false")
            << ",\"buildCached\":" << (report.buildCached ? "true" : "false")
            << ",\"noRestoreUsed\":" << (report.noRestoreUsed ? "true" : "false")
            << ",\"componentsCached\":" << (report.componentsCached ? "true" : "false")
            << "},\"diagnostics\":";
        appendDiagnosticsJson(out, report.diagnostics);
        if (command.profileJsonPath.has_value()) {
          std::error_code pec;
          fs::path p = fs::absolute(*command.profileJsonPath, pec);
          out << ",\"profileJson\":\"" << jsonEscape((pec ? *command.profileJsonPath : p).generic_string()) << '"';
        }
        if (command.traceJsonPath.has_value()) {
          std::error_code tec;
          fs::path p = fs::absolute(*command.traceJsonPath, tec);
          out << ",\"traceJson\":\"" << jsonEscape((tec ? *command.traceJsonPath : p).generic_string()) << '"';
        }
        out << "}\n";
      } else {
        for (const Stage& s : stages) {
          out << (s.passed ? "[PASS] " : "[FAIL] ") << s.name << ": " << s.detail << '\n';
        }
      }
    };

    // Stage 1: doctor
    const fs::path doctorExe = ctx.sdkRoot / fs::path(ctx.sdk.tools.doctor);
    const auto docProc =
        detail::runChildProcess(doctorExe,
                                {"--sdk", ctx.sdkRoot.generic_string(), "--project", ctx.projectRoot.generic_string(), "--json"},
                                ctx.projectRoot, {}, true);
    if (!docProc.started || docProc.exitCode != 0) {
      allOk = false;
      stages.push_back({"doctor", false, docProc.started ? docProc.output : docProc.launchError});
      emitSummary();
      return kExitCommandFailed;
    }
    stages.push_back({"doctor", true, "SDK, runtime C ABI, Vulkan, .NET, and project manifest healthy"});

    // Stage 2: cook
    auto texOpts = resolveProjectTextureCookOptions(ctx.project, hostDesktopPlatform(), command.textureFormat,
                                                    command.noMipmaps);
    if (texOpts.isErr()) {
      allOk = false;
      stages.push_back({"cook", false, texOpts.error()});
      emitSummary();
      return kExitUsageOrConfigError;
    }
    const CookCacheMode cacheMode =
        command.forceCook ? CookCacheMode::ForceRecookAndStamp : CookCacheMode::Incremental;
    std::string cookLog;
    const fs::path cookedDir = ctx.projectRoot / fs::path(ctx.project.cookedDir);
    const auto cookStart = Clock::now();
    auto cooked = cookProjectAssets(ctx, cookedDir, true, cookLog, cacheMode, texOpts.value());
    report.cookMs = elapsedMs(cookStart);
    if (cooked.isErr()) {
      allOk = false;
      stages.push_back({"cook", false, cooked.error()});
      emitSummary();
      return kExitCommandFailed;
    }
    report.cookCached = cooked.value().cached;
    stages.push_back({"cook", true,
                      std::to_string(cooked.value().assetCount) + " asset(s) " +
                          (report.cookCached ? "cached" : "cooked")});

    // Stage 3: build (+ component validation & manifest staging)
    const auto buildStart = Clock::now();
    if (isManagedProjectUpToDate(ctx, command.config)) {
      report.buildCached = true;
      report.buildMs = elapsedMs(buildStart);
    } else {
      std::string buildLog;
      auto built = buildManagedProject(ctx, command.config, true, buildLog);
      report.buildMs = elapsedMs(buildStart);
      auto parsedDiags = parseScriptDiagnostics(buildLog);
      report.diagnostics.insert(report.diagnostics.end(), parsedDiags.begin(), parsedDiags.end());
      if (built.isErr()) {
        allOk = false;
        std::string detail = built.error();
        if (!parsedDiags.empty()) detail += ": " + formatDiagnosticSummary(parsedDiags.front());
        stages.push_back({"build", false, detail});
        emitSummary();
        return kExitCommandFailed;
      }
      report.noRestoreUsed = built.value();
    }
    {
      const auto compStart = Clock::now();
      const fs::path stageRoot = cookedDir.parent_path();
      const fs::path logicDll = findBuiltGameLogicDll(ctx.projectRoot, ctx.project, command.config);
      auto compRes = runComponentsCliValidate(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, ctx.project,
                                              cookedDir / "asset_catalog.txt", logicDll, stageRoot,
                                              cookedDir / "scene_components_manifest.json", std::nullopt,
                                              cacheMode);
      report.componentsMs = elapsedMs(compStart);
      if (compRes.isErr() || !compRes.value().ok) {
        allOk = false;
        const std::string detail = compRes.isErr() ? compRes.error() : compRes.value().diagnosticsArray;
        report.diagnostics.push_back(ScriptDiagnostic{"component", "error", "GSC", detail, "", 0, 0, detail});
        stages.push_back({"components", false, detail});
        emitSummary();
        return kExitCommandFailed;
      }
      report.componentsCached = compRes.value().cached;
      if (auto physRes = runPhysicsShapesCook(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, stageRoot, cookedDir, cacheMode);
          physRes.isErr()) {
        allOk = false;
        report.diagnostics.push_back(ScriptDiagnostic{"physics", "error", "PHYS", physRes.error(), "", 0, 0, physRes.error()});
        stages.push_back({"physics", false, physRes.error()});
        emitSummary();
        return kExitCommandFailed;
      }
    }
    if (hasProjectUiAssets(ctx.projectRoot)) {
      const auto uiStart = Clock::now();
      auto uiRes = runUiCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, cookedDir / "ui_package", cacheMode);
      report.uiMs = elapsedMs(uiStart);
      if (uiRes.isErr() || !uiRes.value().ok) {
        allOk = false;
        const std::string detail = uiRes.isErr() ? uiRes.error() : uiRes.value().diagnosticsArray;
        report.diagnostics.push_back(ScriptDiagnostic{"ui", "error", "UI", detail, "", 0, 0, detail});
        stages.push_back({"ui", false, detail});
        emitSummary();
        return kExitCommandFailed;
      }
      report.uiCached = uiRes.value().cached;
    }
    if (hasProjectAnimationAssets(ctx.projectRoot)) {
      const auto animStart = Clock::now();
      auto animRes = runAnimCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, cookedDir / "anim_package",
                                            cookedDir, cacheMode);
      report.animMs = elapsedMs(animStart);
      if (animRes.isErr() || !animRes.value().ok) {
        allOk = false;
        const std::string detail = animRes.isErr() ? animRes.error() : animRes.value().diagnosticsArray;
        report.diagnostics.push_back(ScriptDiagnostic{"anim", "error", "ANIM", detail, "", 0, 0, detail});
        stages.push_back({"anim", false, detail});
        emitSummary();
        return kExitCommandFailed;
      }
      report.animCached = animRes.value().cached;
    }
    if (hasProjectVfxAssets(ctx.projectRoot)) {
      const auto vfxStart = Clock::now();
      auto vfxRes = runVfxCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, cookedDir / "vfx_package",
                                          "desktop", cookedDir / "asset_catalog.txt", cacheMode);
      report.vfxMs = elapsedMs(vfxStart);
      if (vfxRes.isErr() || !vfxRes.value().ok) {
        allOk = false;
        const std::string detail = vfxRes.isErr() ? vfxRes.error() : vfxRes.value().diagnosticsArray;
        report.diagnostics.push_back(ScriptDiagnostic{"vfx", "error", "VFX", detail, "", 0, 0, detail});
        stages.push_back({"vfx", false, detail});
        emitSummary();
        return kExitCommandFailed;
      }
      report.vfxCached = vfxRes.value().cached;
    }
    stages.push_back({"build", true,
                      "dotnet build (" + command.config + ") " +
                          (report.buildCached ? "cached" : (report.noRestoreUsed ? "succeeded (--no-restore)" : "succeeded"))});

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
    if (command.profileJsonPath.has_value()) {
      smokeArgs.push_back("--profile-json");
      smokeArgs.push_back(fs::absolute(*command.profileJsonPath, absEc).generic_string());
    }
    if (command.traceJsonPath.has_value()) {
      smokeArgs.push_back("--trace-json");
      smokeArgs.push_back(fs::absolute(*command.traceJsonPath, absEc).generic_string());
    }
    if (command.failOnAssertion) smokeArgs.push_back("--fail-on-assertion");
    if (command.saveDir.has_value()) {
      smokeArgs.push_back("--save-dir");
      smokeArgs.push_back(fs::absolute(*command.saveDir, absEc).generic_string());
    }
    if (command.noValidation) smokeArgs.push_back("--no-validation");
    if (command.presentMode.has_value()) {
      smokeArgs.push_back("--present-mode");
      smokeArgs.push_back(*command.presentMode);
    }
    const std::vector<std::pair<std::string, std::string>> env = {{"ATLANTIS_SDK_ROOT", ctx.sdkRoot.string()}};
    const auto launchStart = Clock::now();
    const auto smokeProc = detail::runChildProcess(exe, smokeArgs, ctx.projectRoot, env, true);
    report.launchMs = elapsedMs(launchStart);
    auto runtimeDiags = parseScriptDiagnostics(smokeProc.output);
    report.diagnostics.insert(report.diagnostics.end(), runtimeDiags.begin(), runtimeDiags.end());

    if (!smokeProc.started) {
      allOk = false;
      stages.push_back({"smoke", false, smokeProc.launchError});
    } else if (smokeProc.exitCode != 0) {
      allOk = false;
      std::string detail = "game exited with code " + std::to_string(smokeProc.exitCode);
      if (!runtimeDiags.empty()) detail += ": " + formatDiagnosticSummary(runtimeDiags.front());
      stages.push_back({"smoke", false, detail});
    } else if (hasValidationOrRuntimeError(smokeProc.output)) {
      allOk = false;
      std::string detail = "Vulkan validation or runtime error detected in log";
      if (!runtimeDiags.empty()) detail += ": " + formatDiagnosticSummary(runtimeDiags.front());
      stages.push_back({"smoke", false, detail});
    } else if (command.replayPath.has_value()) {
      stages.push_back({"smoke", true, "replayed " + command.replayPath->filename().generic_string() + " cleanly"});
    } else {
      stages.push_back({"smoke", true, "ran " + std::to_string(command.maxFrames.value_or(5)) + " frame(s) cleanly"});
    }

    emitSummary();
    return allOk ? kExitOk : kExitCommandFailed;
  }

  if (command.kind == CommandKind::Publish) {
    const bool isAndroid = (command.publishTarget == "android");
    fs::path outDir = command.outputDir.empty()
                          ? (ctx.projectRoot / "dist" /
                             (ctx.project.name + (isAndroid ? std::string("-android-arm64") : (std::string("-") + kHostRid))))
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

    if (isAndroid) {
      const fs::path androidCapiRel = (ctx.sdk.android.has_value() && ctx.sdk.android->runtimeCapiArm64.has_value())
                                          ? fs::path(*ctx.sdk.android->runtimeCapiArm64)
                                          : fs::path("android/arm64-v8a/libatlantis_runtime_capi.so");
      const fs::path androidHostRel = (ctx.sdk.android.has_value() && ctx.sdk.android->hostActivitySource.has_value())
                                          ? fs::path(*ctx.sdk.android->hostActivitySource)
                                          : fs::path("sdk/android/AtlantisGameActivity.cs");
      const fs::path androidCapiSo = ctx.sdkRoot / androidCapiRel;
      const fs::path androidHostCs = ctx.sdkRoot / androidHostRel;
      if (!fs::is_regular_file(androidCapiSo, ec)) {
        return failPublish("Android native runtime missing in SDK: " + androidCapiSo.generic_string() +
                           " (run atlantis_doctor --android --json)");
      }
      if (!fs::is_regular_file(androidHostCs, ec)) {
        return failPublish("Android host activity source missing in SDK: " + androidHostCs.generic_string());
      }

      const fs::path assetsBundle = stagingDir / "assets_bundle";
      const fs::path jniLibsDir = stagingDir / "jniLibs" / "arm64-v8a";
      const fs::path appDir = stagingDir / "android_app";
      const fs::path finalStage = stagingDir / "final_pkg";
      fs::create_directories(assetsBundle, ec);
      fs::create_directories(jniLibsDir, ec);
      fs::create_directories(appDir, ec);
      fs::create_directories(finalStage, ec);

      // 1. Cook project assets fresh into assets_bundle/cooked/ (Android -> ASTC 4x4 + mipmaps).
      auto androidTexOpts = resolveProjectTextureCookOptions(ctx.project, "android", command.textureFormat,
                                                             command.noMipmaps);
      if (androidTexOpts.isErr()) return failPublish(androidTexOpts.error());
      std::string cookLog;
      auto cooked = cookProjectAssets(ctx, assetsBundle / "cooked", false, cookLog, CookCacheMode::FreshNoStamp,
                                      androidTexOpts.value());
      if (cooked.isErr()) return failPublish("android publish cook failed: " + cooked.error());

      // 2. Build unmodified GameLogic and validate component sidecars into assets_bundle/.
      const fs::path logicProj = ctx.projectRoot / fs::path(ctx.project.gameplay.logicProject);
      const std::vector<std::pair<std::string, std::string>> env = {{"ATLANTIS_SDK_ROOT", ctx.sdkRoot.string()}};
      const auto logicProc = detail::runChildProcess(
          "dotnet", {"build", logicProj.generic_string(), "-c", command.config, "--nologo"}, ctx.projectRoot, env, false);
      if (!logicProc.started || logicProc.exitCode != 0) return failPublish("dotnet build GameLogic failed");
      const fs::path logicDll = findBuiltGameLogicDll(ctx.projectRoot, ctx.project, command.config);
      auto compRes = runComponentsCliValidate(
          ctx.sdkRoot, ctx.sdk, ctx.projectRoot, ctx.project, assetsBundle / "cooked" / "asset_catalog.txt",
          logicDll, assetsBundle, assetsBundle / "cooked" / "scene_components_manifest.json", std::nullopt);
      if (compRes.isErr() || !compRes.value().ok) {
        return failPublish("component validation failed: " +
                           (compRes.isErr() ? compRes.error() : compRes.value().diagnosticsArray));
      }
      if (auto physRes = runPhysicsShapesCook(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, assetsBundle,
                                              assetsBundle / "cooked", CookCacheMode::FreshNoStamp);
          physRes.isErr()) {
        return failPublish("android publish physics shape cook failed: " + physRes.error());
      }

      // 3. Stage Android-group shaders, fallback assets, optional audio, and package_manifest.json.
      auto shadersCopied = copySdkShadersToPackage(ctx, assetsBundle / "shaders", std::string_view("android"));
      if (shadersCopied.isErr()) return failPublish(shadersCopied.error());
      const fs::path dstAssets = assetsBundle / "assets";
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
      fs::copy_file(ctx.projectRoot / "atlantis.project.json", assetsBundle / "atlantis.project.json",
                    fs::copy_options::overwrite_existing, ec);
      const fs::path srcAudio = ctx.projectRoot / "assets" / "audio";
      if (fs::is_directory(srcAudio, ec)) {
        fs::copy(srcAudio, dstAssets / "audio",
                 fs::copy_options::recursive | fs::copy_options::overwrite_existing, ec);
      }
      if (hasProjectUiAssets(ctx.projectRoot)) {
        auto uiRes = runUiCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, dstAssets / "ui",
                                          CookCacheMode::FreshNoStamp);
        if (uiRes.isErr() || !uiRes.value().ok) {
          return failPublish("UI validation/packaging failed: " +
                             (uiRes.isErr() ? uiRes.error() : uiRes.value().diagnosticsArray));
        }
      }
      bool hasAnimPackage = false;
      if (hasProjectAnimationAssets(ctx.projectRoot)) {
        const fs::path animPkgDir = assetsBundle / "cooked" / "anim_package";
        auto animRes = runAnimCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, animPkgDir,
                                              assetsBundle / "cooked", CookCacheMode::FreshNoStamp);
        if (animRes.isErr() || !animRes.value().ok) {
          return failPublish("animation validation/packaging failed: " +
                             (animRes.isErr() ? animRes.error() : animRes.value().diagnosticsArray));
        }
        auto isoRes = runAnimCliIsolatedVerify(ctx.sdkRoot, ctx.sdk, animPkgDir);
        if (isoRes.isErr() || !isoRes.value().ok) {
          return failPublish("isolated animation package verification failed: " +
                             (isoRes.isErr() ? isoRes.error() : isoRes.value().diagnosticsArray));
        }
        hasAnimPackage = true;
      }
      bool hasVfxPackage = false;
      if (hasProjectVfxAssets(ctx.projectRoot)) {
        const fs::path vfxPkgDir = assetsBundle / "cooked" / "vfx_package";
        const fs::path cookedCatalog = assetsBundle / "cooked" / "asset_catalog.txt";
        auto vfxRes = runVfxCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, vfxPkgDir,
                                            "mobile", cookedCatalog, CookCacheMode::FreshNoStamp);
        if (vfxRes.isErr() || !vfxRes.value().ok) {
          return failPublish("VFX validation/packaging failed: " +
                             (vfxRes.isErr() ? vfxRes.error() : vfxRes.value().diagnosticsArray));
        }
        auto isoRes = runVfxCliIsolatedVerify(ctx.sdkRoot, ctx.sdk, vfxPkgDir, "mobile", cookedCatalog);
        if (isoRes.isErr() || !isoRes.value().ok) {
          return failPublish("isolated VFX package verification failed: " +
                             (isoRes.isErr() ? isoRes.error() : isoRes.value().diagnosticsArray));
        }
        hasVfxPackage = true;
      }
      auto androidRuntimeData = stageProjectRuntimeData(ctx.projectRoot, ctx.project, assetsBundle);
      if (androidRuntimeData.isErr()) {
        return failPublish("failed staging Android runtimeData: " + androidRuntimeData.error());
      }
      if (auto forbidden = findForbiddenPublishedAuthoringBinary(assetsBundle); forbidden.has_value()) {
        return failPublish("forbidden authoring binary found in published Android bundle: " + *forbidden);
      }
      const std::string androidContentSha = computePackageContentSha256(assetsBundle, androidRuntimeData.value());

      const std::string apkName = ctx.project.name + "-android-arm64.apk";
      std::ostringstream pkgJson;
      pkgJson << "{\n"
              << "  \"schemaVersion\": 1,\n"
              << "  \"name\": \"" << jsonEscape(ctx.project.name) << "\",\n"
              << "  \"engineVersion\": \"" << pm::toString(ctx.sdk.engineVersion) << "\",\n"
              << "  \"platform\": \"android-arm64\",\n"
              << "  \"configuration\": \"" << jsonEscape(command.config) << "\",\n"
              << "  \"apk\": \"" << jsonEscape(apkName) << "\",\n"
              << "  \"entrySceneGuid\": \"" << as::toString(ctx.project.entrySceneGuid) << "\",\n"
              << "  \"catalog\": \"cooked/asset_catalog.txt\",\n"
              << "  \"shaderManifest\": \"shaders/shader_manifest.json\",\n"
              << "  \"componentsManifest\": \"cooked/scene_components_manifest.json\"";
      if (hasAnimPackage) {
        pkgJson << ",\n  \"animPackage\": \"cooked/anim_package/anim_package.manifest.json\"";
      }
      if (hasVfxPackage) {
        pkgJson << ",\n  \"vfxPackage\": \"cooked/vfx_package/vfx_package.manifest.json\"";
      }
      appendRuntimeDataManifestJson(pkgJson, androidRuntimeData.value(), androidContentSha);
      pkgJson << "\n}\n";
      if (!writeFileText(assetsBundle / "package_manifest.json", pkgJson.str()) ||
          !writeFileText(finalStage / "package_manifest.json", pkgJson.str())) {
        return failPublish("failed to write Android package_manifest.json");
      }

      // 4. Stage arm64-v8a native libraries (and optional VVL in Debug).
      fs::copy_file(androidCapiSo, jniLibsDir / "libatlantis_runtime_capi.so", fs::copy_options::overwrite_existing, ec);
      if (ec) return failPublish("failed to copy libatlantis_runtime_capi.so");
      if (command.config == "Debug" && ctx.sdk.android.has_value() && ctx.sdk.android->validationLayerArm64.has_value()) {
        const fs::path vvlSrc = ctx.sdkRoot / fs::path(*ctx.sdk.android->validationLayerArm64);
        if (fs::is_regular_file(vvlSrc, ec)) {
          fs::copy_file(vvlSrc, jniLibsDir / "libVkLayer_khronos_validation.so", fs::copy_options::overwrite_existing, ec);
        }
      }

      // 5. Generate isolated ephemeral net10.0-android host project referencing unmodified GameLogic.csproj.
      std::string appIdSuffix = sanitizeSlug(ctx.project.name);
      if (appIdSuffix.empty() || !std::isalpha(static_cast<unsigned char>(appIdSuffix.front()))) {
        appIdSuffix = "game_" + appIdSuffix;
      }
      for (char& c : appIdSuffix) {
        if (c == '-') c = '_';
      }
      const std::string appId = "com.atlantis." + appIdSuffix;

      const std::string manifestXml =
          "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"
          "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\">\n"
          "  <uses-feature android:name=\"android.hardware.vulkan.level\" android:required=\"true\" />\n"
          "  <application android:label=\"" + ctx.project.name + "\">\n"
          "  </application>\n"
          "</manifest>\n";
      const std::string mainActivityCs =
          "using System.Reflection;\n"
          "using Android.App;\n"
          "using Android.Content.PM;\n"
          "using Atlantis.Android;\n\n"
          "namespace " + ctx.project.name + ".AndroidLauncher;\n\n"
          "[Activity(Label = \"" + ctx.project.name + "\", MainLauncher = true, Exported = true,\n"
          "    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]\n"
          "public sealed class MainActivity : AtlantisGameActivity\n"
          "{\n"
          "    protected override Assembly LogicAssembly => Assembly.Load(\"" + ctx.project.gameplay.logicAssembly + "\");\n"
          "}\n";
      const fs::path csprojPath = appDir / (ctx.project.name + "Android.csproj");
      const fs::path engineDll = ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Engine.dll";
      const fs::path gameplayDll = ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Gameplay.dll";
      const fs::path rulesCoreDll = ctx.sdkRoot / "sdk" / "dotnet" / "Atlantis.Rules.Core.dll";
      std::ostringstream csproj;
      csproj << "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
             << "  <PropertyGroup>\n"
             << "    <TargetFramework>net10.0-android</TargetFramework>\n"
             << "    <SupportedOSPlatformVersion>29.0</SupportedOSPlatformVersion>\n"
             << "    <OutputType>Exe</OutputType>\n"
             << "    <ApplicationId>" << appId << "</ApplicationId>\n"
             << "    <ApplicationTitle>" << ctx.project.name << "</ApplicationTitle>\n"
             << "    <RuntimeIdentifier>android-arm64</RuntimeIdentifier>\n"
             << "    <AndroidPackageFormat>apk</AndroidPackageFormat>\n"
             << "    <EmbedAssembliesIntoApk>true</EmbedAssembliesIntoApk>\n"
             << "    <AndroidUseSharedRuntime>false</AndroidUseSharedRuntime>\n"
             << "    <AndroidEnableMarshalMethods>true</AndroidEnableMarshalMethods>\n"
             << "    <PublishTrimmed>false</PublishTrimmed>\n"
             << "    <RunAOTCompilation>false</RunAOTCompilation>\n"
             << "    <AndroidLinkMode>None</AndroidLinkMode>\n"
             << "    <AndroidEnableProfiledAot>false</AndroidEnableProfiledAot>\n"
             << "    <Nullable>enable</Nullable>\n"
             << "    <ImplicitUsings>disable</ImplicitUsings>\n"
             << "  </PropertyGroup>\n"
             << "  <ItemGroup>\n"
             << "    <ProjectReference Include=\"" << logicProj.generic_string() << "\" />\n"
             << "    <Reference Include=\"Atlantis.Engine\"><HintPath>" << engineDll.generic_string() << "</HintPath></Reference>\n"
             << "    <Reference Include=\"Atlantis.Gameplay\"><HintPath>" << gameplayDll.generic_string() << "</HintPath></Reference>\n";
      if (fs::is_regular_file(rulesCoreDll, ec)) {
        csproj << "    <Reference Include=\"Atlantis.Rules.Core\"><HintPath>" << rulesCoreDll.generic_string()
               << "</HintPath></Reference>\n";
      }
      csproj << "    <Compile Include=\"" << androidHostCs.generic_string() << "\" Link=\"AtlantisGameActivity.cs\" />\n"
             << "    <AndroidNativeLibrary Include=\"" << (jniLibsDir / "*.so").generic_string() << "\" Abi=\"arm64-v8a\" />\n"
             << "    <AndroidAsset Include=\"" << (assetsBundle / "**" / "*").generic_string()
             << "\" Link=\"atlantis/%(RecursiveDir)%(Filename)%(Extension)\" />\n"
             << "  </ItemGroup>\n"
             << "</Project>\n";
      if (!writeFileText(appDir / "AndroidManifest.xml", manifestXml) ||
          !writeFileText(appDir / "MainActivity.cs", mainActivityCs) ||
          !writeFileText(csprojPath, csproj.str())) {
        return failPublish("failed to generate ephemeral Android host project");
      }

      const fs::path androidOutDir = stagingDir / "dotnet_android_out";
      std::vector<std::string> pubArgs = {
          "publish", csprojPath.generic_string(),
          "-c", command.config,
          "-f", "net10.0-android",
          "-r", "android-arm64",
          "-o", androidOutDir.generic_string(),
          "--nologo",
      };
      if (const auto androidSdk = resolveAndroidSdkDir()) {
        pubArgs.push_back("-p:AndroidSdkDirectory=" + androidSdk->generic_string());
      }
      const auto pubProc = detail::runChildProcess("dotnet", pubArgs, appDir, env, false);
      if (!pubProc.started || pubProc.exitCode != 0) {
        return failPublish("dotnet publish (net10.0-android) failed (run atlantis_doctor --android --json)");
      }

      fs::path builtApk;
      for (const auto& dir : {androidOutDir, appDir / "bin" / command.config / "net10.0-android" / "android-arm64"}) {
        if (!fs::is_directory(dir, ec)) continue;
        for (const auto& entry : fs::recursive_directory_iterator(dir, ec)) {
          if (!entry.is_regular_file(ec) || entry.path().extension() != ".apk") continue;
          const std::string fn = entry.path().filename().generic_string();
          if (fn.find("-Signed.apk") != std::string::npos) {
            builtApk = entry.path();
            break;
          }
          if (builtApk.empty()) builtApk = entry.path();
        }
        if (!builtApk.empty() && builtApk.filename().generic_string().find("-Signed.apk") != std::string::npos) break;
      }
      if (builtApk.empty()) return failPublish("dotnet publish succeeded but no .apk artifact was produced");
      fs::copy_file(builtApk, finalStage / apkName, fs::copy_options::overwrite_existing, ec);
      if (ec) return failPublish("failed to copy built APK into package");

      // 6. Atomic swap finalStage into outDir.
      fs::remove_all(backupDir, ec);
      const bool hadExisting = fs::exists(outDir, ec);
      if (hadExisting) {
        fs::rename(outDir, backupDir, ec);
        if (ec) return failPublish("failed to move prior Android package aside: " + ec.message());
      }
      fs::rename(finalStage, outDir, ec);
      if (ec) {
        std::error_code rec;
        if (hadExisting) fs::rename(backupDir, outDir, rec);
        return failPublish("failed to commit staged Android package: " + ec.message());
      }
      if (hadExisting) fs::remove_all(backupDir, ec);
      fs::remove_all(stagingDir, ec);

      out << "Published '" << ctx.project.name << "' (android-arm64, " << command.config << ") -> "
          << (outDir / apkName).generic_string() << '\n';
      return kExitOk;
    }

    // 1. Cook project assets directly into <staging>/cooked/ (Windows -> BC7 + mipmaps).
    auto winTexOpts = resolveProjectTextureCookOptions(ctx.project, command.publishTarget, command.textureFormat,
                                                       command.noMipmaps);
    if (winTexOpts.isErr()) return failPublish(winTexOpts.error());
    std::string log;
    auto cooked = cookProjectAssets(ctx, stagingDir / "cooked", false, log, CookCacheMode::FreshNoStamp,
                                    winTexOpts.value());
    if (cooked.isErr()) return failPublish("publish cook failed: " + cooked.error());

    // 2. Publish managed Launcher + GameLogic + Atlantis.Engine + Atlantis.Gameplay.
    const fs::path launcher = ctx.projectRoot / fs::path(ctx.project.gameplay.launcherProject);
    std::vector<std::string> pubArgs = {"publish", launcher.generic_string(), "-c", command.config, "-o",
                                        stagingDir.generic_string(), "--nologo"};
    if (command.selfContained) {
      pubArgs.push_back("-r");
      pubArgs.push_back(kHostRid);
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
    if (auto physRes = runPhysicsShapesCook(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, stagingDir,
                                            stagingDir / "cooked", CookCacheMode::FreshNoStamp);
        physRes.isErr()) {
      return failPublish("publish physics shape cook failed: " + physRes.error());
    }

    // 3. Stage native C ABI library, shaders, fallback assets, and project/package manifests.
    const fs::path capiSrc = ctx.sdkRoot / "bin" / kHostCapiLibName;
    fs::copy_file(capiSrc, stagingDir / kHostCapiLibName, fs::copy_options::overwrite_existing, ec);
    if (ec) return failPublish(std::string("failed to copy ") + kHostCapiLibName + " from SDK");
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
    if (hasProjectUiAssets(ctx.projectRoot)) {
      auto uiRes = runUiCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, dstAssets / "ui",
                                        CookCacheMode::FreshNoStamp);
      if (uiRes.isErr() || !uiRes.value().ok) {
        return failPublish("UI validation/packaging failed: " +
                           (uiRes.isErr() ? uiRes.error() : uiRes.value().diagnosticsArray));
      }
    }
    bool hasAnimPackage = false;
    if (hasProjectAnimationAssets(ctx.projectRoot)) {
      const fs::path animPkgDir = stagingDir / "cooked" / "anim_package";
      auto animRes = runAnimCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, animPkgDir,
                                            stagingDir / "cooked", CookCacheMode::FreshNoStamp);
      if (animRes.isErr() || !animRes.value().ok) {
        return failPublish("animation validation/packaging failed: " +
                           (animRes.isErr() ? animRes.error() : animRes.value().diagnosticsArray));
      }
      auto isoRes = runAnimCliIsolatedVerify(ctx.sdkRoot, ctx.sdk, animPkgDir);
      if (isoRes.isErr() || !isoRes.value().ok) {
        return failPublish("isolated animation package verification failed: " +
                           (isoRes.isErr() ? isoRes.error() : isoRes.value().diagnosticsArray));
      }
      hasAnimPackage = true;
    }
    bool hasVfxPackage = false;
    if (hasProjectVfxAssets(ctx.projectRoot)) {
      const fs::path vfxPkgDir = stagingDir / "cooked" / "vfx_package";
      const fs::path cookedCatalog = stagingDir / "cooked" / "asset_catalog.txt";
      auto vfxRes = runVfxCliBuildPackage(ctx.sdkRoot, ctx.sdk, ctx.projectRoot, vfxPkgDir,
                                          "desktop", cookedCatalog, CookCacheMode::FreshNoStamp);
      if (vfxRes.isErr() || !vfxRes.value().ok) {
        return failPublish("VFX validation/packaging failed: " +
                           (vfxRes.isErr() ? vfxRes.error() : vfxRes.value().diagnosticsArray));
      }
      auto isoRes = runVfxCliIsolatedVerify(ctx.sdkRoot, ctx.sdk, vfxPkgDir, "desktop", cookedCatalog);
      if (isoRes.isErr() || !isoRes.value().ok) {
        return failPublish("isolated VFX package verification failed: " +
                           (isoRes.isErr() ? isoRes.error() : isoRes.value().diagnosticsArray));
      }
      hasVfxPackage = true;
    }
    auto winRuntimeData = stageProjectRuntimeData(ctx.projectRoot, ctx.project, stagingDir);
    if (winRuntimeData.isErr()) {
      return failPublish("failed staging runtimeData: " + winRuntimeData.error());
    }
    // Enforce ADR 0278/0286/0339/0344/0403: published standalone games never ship authoring/CLI binaries or .vfx.json sources.
    if (auto forbidden = findForbiddenPublishedAuthoringBinary(stagingDir); forbidden.has_value()) {
      return failPublish("forbidden authoring binary found in published package: " + *forbidden);
    }
    const std::string winContentSha = computePackageContentSha256(stagingDir, winRuntimeData.value());

    std::ostringstream pkgJson;
    pkgJson << "{\n"
            << "  \"schemaVersion\": 1,\n"
            << "  \"name\": \"" << jsonEscape(ctx.project.name) << "\",\n"
            << "  \"engineVersion\": \"" << pm::toString(ctx.sdk.engineVersion) << "\",\n"
            << "  \"platform\": \"" << kHostRid << "\",\n"
            << "  \"configuration\": \"" << jsonEscape(command.config) << "\",\n"
            << "  \"selfContained\": " << (command.selfContained ? "true" : "false") << ",\n"
            << "  \"executable\": \"" << jsonEscape(ctx.project.name) << kHostExeSuffix << "\",\n"
            << "  \"entrySceneGuid\": \"" << as::toString(ctx.project.entrySceneGuid) << "\",\n"
            << "  \"catalog\": \"cooked/asset_catalog.txt\",\n"
            << "  \"shaderManifest\": \"shaders/shader_manifest.json\",\n"
            << "  \"componentsManifest\": \"cooked/scene_components_manifest.json\"";
    if (hasAnimPackage) {
      pkgJson << ",\n  \"animPackage\": \"cooked/anim_package/anim_package.manifest.json\"";
    }
    if (hasVfxPackage) {
      pkgJson << ",\n  \"vfxPackage\": \"cooked/vfx_package/vfx_package.manifest.json\"";
    }
    appendRuntimeDataManifestJson(pkgJson, winRuntimeData.value(), winContentSha);
    pkgJson << "\n}\n";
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
