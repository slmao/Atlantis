#pragma once

#include <atlantis/result.h>
#include <atlantis/tools/project_model/project_manifest.h>
#include <atlantis/tools/project_model/sdk_manifest.h>

#include <cstdint>
#include <filesystem>
#include <iosfwd>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::tools::project_cli {

constexpr int kExitOk = 0;
constexpr int kExitCommandFailed = 1;
constexpr int kExitUsageOrConfigError = 2;

enum class CommandKind { Help, Create, Build, Run, Test, Publish, ImportGltf, Check };

struct ParsedCommand {
  CommandKind kind = CommandKind::Help;
  std::string name;
  std::string templateName = "blank_csharp";
  std::string config;
  std::filesystem::path projectDir = ".";
  std::filesystem::path outputDir;
  std::filesystem::path sourcePath;
  std::optional<std::filesystem::path> sdkDir;
  std::optional<int> maxFrames;
  std::optional<std::uint16_t> remotePort;
  std::optional<std::filesystem::path> sessionFile;
  std::optional<std::filesystem::path> replayPath;
  std::optional<std::filesystem::path> recordReplayPath;
  std::optional<std::filesystem::path> timingJsonPath;
  std::optional<std::filesystem::path> saveDir;
  std::optional<std::string> impactQuery;
  bool noValidation = false;
  bool skipBuild = false;
  bool json = false;
  bool selfContained = false;
  bool reimport = false;
};

struct CookStep {
  std::string kind;
  std::string rootToken;
  std::string logicalPath;
  std::filesystem::path sourcePath;
};

// Validates a C# / project identifier: ^[A-Za-z][A-Za-z0-9_]{0,63}$.
[[nodiscard]] bool isValidProjectName(std::string_view name) noexcept;
// Validates a safe single-segment template folder name.
[[nodiscard]] bool isValidTemplateName(std::string_view name) noexcept;
[[nodiscard]] std::string usageText();
[[nodiscard]] atlantis::Result<ParsedCommand, std::string> parseProjectCliArgs(
    std::span<const std::string_view> args);

// Plans offline asset-cook steps from a project's committed asset_catalog.txt (including content/ gltf_import).
[[nodiscard]] atlantis::Result<std::vector<CookStep>, std::string> buildCookPlan(
    const std::filesystem::path& projectRoot, const atlantis::tools::project_model::ProjectManifest& manifest);

// Scaffolds a new project from a template directory into an empty target directory.
[[nodiscard]] atlantis::Result<std::filesystem::path, std::string> scaffoldProjectFromTemplate(
    const std::filesystem::path& templateDir, const std::filesystem::path& outputDir, std::string_view projectName,
    const atlantis::tools::project_model::SemVer& engineVersion,
    const atlantis::tools::project_model::SdkManifest* sdk = nullptr);

// Executes a parsed CLI command using sibling/env/--sdk discovery and writes diagnostics to out/err.
[[nodiscard]] int runProjectCli(const ParsedCommand& command, const std::filesystem::path& executablePath,
                                std::ostream& out, std::ostream& err);

}  // namespace atlantis::tools::project_cli
