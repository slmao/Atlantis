#include <atlantis/tools/project_cli/project_cli.h>

#include <atlantis/asset_system/asset_catalog_source.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/shader_system/shader_manifest.h>

#include "process_util.h"

#include <algorithm>
#include <cctype>
#include <charconv>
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
  const fs::path assetsRoot = ctx.projectRoot / fs::path(ctx.project.assetsRoot);
  const fs::path catalogSource = ctx.projectRoot / fs::path(ctx.project.catalogSource);

  std::ostringstream decls;
  for (const CookStep& step : steps) {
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
    decls << step.kind << '\t' << step.rootToken << '\t' << step.logicalPath << '\n';
  }

  std::vector<std::string> fragments;
  for (const auto& entry : fs::recursive_directory_iterator(cookedOutDir, ec)) {
    if (!entry.is_regular_file(ec)) continue;
    const std::string name = entry.path().filename().generic_string();
    if (name.ends_with(".catalog.txt")) fragments.push_back(entry.path().generic_string());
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
         "      [--no-validation] [--skip-build]\n"
         "  test [--project <dir>] [--config Debug|Release] [--sdk <dir>]\n"
         "       [--frames <n> | --replay <path>] [--timing-json <path>] [--no-validation] [--json]\n"
         "  publish [--project <dir>] [--out <dir>] [--config Release|Debug] [--sdk <dir>] [--self-contained]\n";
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
    } else if (a == "--no-validation" && (cmd.kind == CommandKind::Run || cmd.kind == CommandKind::Test)) {
      cmd.noValidation = true;
    } else if (a == "--skip-build" && cmd.kind == CommandKind::Run) {
      cmd.skipBuild = true;
    } else if (a == "--json" && cmd.kind == CommandKind::Test) {
      cmd.json = true;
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
  std::vector<CookStep> steps;
  steps.reserve(parsed.value().entries().size());
  for (const as::CatalogSourceEntry& entry : parsed.value().entries()) {
    if (entry.type == as::CatalogAssetType::GltfImport) {
      return R::Err("gltf_import entries are not supported by M1 offline project cook (planned for M2B): " + entry.path);
    }
    const fs::path source = assetsRoot / fs::path(entry.path);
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

  auto ctxRes = loadSdkAndProject(command, executablePath);
  if (ctxRes.isErr()) {
    err << "atlantis_project: " << ctxRes.error() << '\n';
    return kExitUsageOrConfigError;
  }
  const LoadedContext& ctx = ctxRes.value();

  if (command.kind == CommandKind::Build) {
    std::string log;
    const fs::path cookedDir = ctx.projectRoot / fs::path(ctx.project.cookedDir);
    auto cooked = cookProjectAssets(ctx, cookedDir, false, log);
    if (cooked.isErr()) {
      err << "atlantis_project: " << cooked.error() << '\n';
      return kExitCommandFailed;
    }
    auto built = buildManagedProject(ctx, command.config, false, log);
    if (built.isErr()) {
      err << "atlantis_project: " << built.error() << '\n';
      return kExitCommandFailed;
    }
    out << "Built '" << ctx.project.name << "' (" << command.config << ", " << cooked.value() << " asset(s))\n";
    return kExitOk;
  }

  if (command.kind == CommandKind::Run) {
    if (!command.skipBuild) {
      std::string log;
      const fs::path cookedDir = ctx.projectRoot / fs::path(ctx.project.cookedDir);
      auto cooked = cookProjectAssets(ctx, cookedDir, false, log);
      if (cooked.isErr()) {
        err << "atlantis_project: " << cooked.error() << '\n';
        return kExitCommandFailed;
      }
      auto built = buildManagedProject(ctx, command.config, false, log);
      if (built.isErr()) {
        err << "atlantis_project: " << built.error() << '\n';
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

    // Stage 3: build
    std::string buildLog;
    auto built = buildManagedProject(ctx, command.config, true, buildLog);
    if (built.isErr()) {
      allOk = false;
      stages.push_back({"build", false, built.error()});
      emitSummary();
      return kExitCommandFailed;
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
    const fs::path outDir = command.outputDir.empty()
                                ? (ctx.projectRoot / "dist" / (ctx.project.name + "-win-x64"))
                                : command.outputDir;
    std::error_code ec;
    fs::remove_all(outDir, ec);
    fs::create_directories(outDir, ec);
    if (ec) {
      err << "atlantis_project: cannot create publish output directory: " << outDir.generic_string() << '\n';
      return kExitCommandFailed;
    }

    // 1. Cook project assets directly into <out>/cooked/.
    std::string log;
    auto cooked = cookProjectAssets(ctx, outDir / "cooked", false, log);
    if (cooked.isErr()) {
      err << "atlantis_project: publish cook failed: " << cooked.error() << '\n';
      return kExitCommandFailed;
    }

    // 2. Publish managed Launcher + GameLogic + Atlantis.Engine + Atlantis.Gameplay.
    const fs::path launcher = ctx.projectRoot / fs::path(ctx.project.gameplay.launcherProject);
    std::vector<std::string> pubArgs = {"publish", launcher.generic_string(), "-c", command.config, "-o",
                                        outDir.generic_string(), "--nologo"};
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
    if (!pubProc.started || pubProc.exitCode != 0) {
      err << "atlantis_project: dotnet publish failed\n";
      return kExitCommandFailed;
    }

    // 3. Stage native C ABI DLL, shaders, fallback assets, and project/package manifests.
    const fs::path capiSrc = ctx.sdkRoot / "bin" / "atlantis_runtime_capi.dll";
    fs::copy_file(capiSrc, outDir / "atlantis_runtime_capi.dll", fs::copy_options::overwrite_existing, ec);
    if (ec) {
      err << "atlantis_project: failed to copy atlantis_runtime_capi.dll from SDK\n";
      return kExitCommandFailed;
    }
    auto shadersCopied = copySdkShadersToPackage(ctx, outDir / "shaders");
    if (shadersCopied.isErr()) {
      err << "atlantis_project: " << shadersCopied.error() << '\n';
      return kExitCommandFailed;
    }
    const fs::path dstAssets = outDir / "assets";
    fs::create_directories(dstAssets, ec);
    const std::pair<std::string, std::string> assetCopies[] = {
        {ctx.sdk.assets.minimalCube, "minimal_cube.amesh"},
        {ctx.sdk.assets.minimalCubeMeta, "minimal_cube.amesh.meta"},
        {ctx.sdk.assets.defaultEnvironment, "default_environment.aenv"},
        {ctx.sdk.assets.defaultEnvironmentMeta, "default_environment.aenv.meta"},
    };
    for (const auto& [rel, name] : assetCopies) {
      fs::copy_file(ctx.sdkRoot / fs::path(rel), dstAssets / name, fs::copy_options::overwrite_existing, ec);
      if (ec) {
        err << "atlantis_project: failed to copy SDK asset " << rel << '\n';
        return kExitCommandFailed;
      }
    }
    fs::copy_file(ctx.projectRoot / "atlantis.project.json", outDir / "atlantis.project.json",
                  fs::copy_options::overwrite_existing, ec);
    if (ec) {
      err << "atlantis_project: failed to copy atlantis.project.json\n";
      return kExitCommandFailed;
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
            << "  \"shaderManifest\": \"shaders/shader_manifest.json\"\n"
            << "}\n";
    if (!writeFileText(outDir / "package_manifest.json", pkgJson.str())) {
      err << "atlantis_project: failed to write package_manifest.json\n";
      return kExitCommandFailed;
    }

    out << "Published '" << ctx.project.name << "' (" << command.config << ") -> " << outDir.generic_string() << '\n';
    return kExitOk;
  }

  return kExitUsageOrConfigError;
}

}  // namespace atlantis::tools::project_cli
