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
  std::string publishTarget = "windows";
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
  std::optional<std::filesystem::path> profileJsonPath;
  std::optional<std::filesystem::path> traceJsonPath;
  std::optional<std::filesystem::path> iterationTimingJsonPath;
  std::optional<std::filesystem::path> saveDir;
  std::optional<std::string> presentMode;
  std::optional<std::string> impactQuery;
  std::optional<std::string> textureFormat;  // Spec 0329 R5: CLI override (auto|bc7|astc4x4|rgba8)
  bool noValidation = false;
  bool failOnAssertion = false;
  bool skipBuild = false;
  bool forceCook = false;
  bool noMipmaps = false;  // Spec 0329 R5: CLI override disabling cook-time mipmaps
  bool json = false;
  bool selfContained = false;
  bool reimport = false;
};

// Spec 0329 R5: resolved per-target texture cook configuration forwarded to atlantis_asset_cooker.
struct TextureCookOptions {
  std::string targetPlatform = "windows";  // "windows" | "linux" | "android" | "macos" | "ios"
  std::string resolvedFormat = "bc7";      // "bc7" | "astc4x4" | "rgba8"
  bool generateMipmaps = true;
};

// Resolves effective texture format for a project and target platform:
// "auto": windows|linux -> "bc7", android|macos|ios -> "astc4x4" (Spec 0329 R5).
[[nodiscard]] atlantis::Result<TextureCookOptions, std::string> resolveProjectTextureCookOptions(
    const atlantis::tools::project_model::ProjectManifest& project, std::string_view targetPlatform,
    const std::optional<std::string>& cliTextureFormat = std::nullopt, bool cliNoMipmaps = false);

struct CookStep {
  std::string kind;
  std::string rootToken;
  std::string logicalPath;
  std::filesystem::path sourcePath;
  std::string guid;        // canonical RFC 9562 GUID from asset_catalog.txt (Spec 0240 R1)
  std::string colorSpace;  // "srgb" | "unorm" | "" (omitted for non-texture and .dds, Spec 0240 R2)
};

// Structured compiler, runtime, component, or tool diagnostic (Spec 0223 R2).
struct ScriptDiagnostic {
  std::string kind;      // "compiler", "runtime", "component", "tool"
  std::string severity;  // "error", "warning"
  std::string code;
  std::string message;
  std::string file;
  int line = 0;
  int column = 0;
  std::string raw;
};

// Per-stage iteration timing and diagnostics report (atlantis.iteration_report/1, Spec 0223 R2).
struct IterationTimingReport {
  std::string command;
  bool ok = false;
  std::string project;
  std::string config;
  double cookMs = 0.0;
  double buildMs = 0.0;
  double componentsMs = 0.0;
  double uiMs = 0.0;
  double animMs = 0.0;
  double vfxMs = 0.0;
  double launchMs = 0.0;
  double totalMs = 0.0;
  bool cookCached = false;
  bool buildCached = false;
  bool noRestoreUsed = false;
  bool componentsCached = false;
  bool uiCached = false;
  bool animCached = false;
  bool vfxCached = false;
  std::vector<ScriptDiagnostic> diagnostics;
};

// Validates a C# / project identifier: ^[A-Za-z][A-Za-z0-9_]{0,63}$.
[[nodiscard]] bool isValidProjectName(std::string_view name) noexcept;
// Validates a safe single-segment template folder name.
[[nodiscard]] bool isValidTemplateName(std::string_view name) noexcept;
[[nodiscard]] std::string usageText();
[[nodiscard]] atlantis::Result<ParsedCommand, std::string> parseProjectCliArgs(
    std::span<const std::string_view> args);

// Parses MSBuild C# compiler diagnostics and Atlantis.Engine runtime exception frames (Spec 0223 R2).
[[nodiscard]] std::vector<ScriptDiagnostic> parseScriptDiagnostics(std::string_view rawOutput);
// Serializes atlantis.iteration_report/1 compact JSON (Spec 0223 R2).
[[nodiscard]] std::string serializeIterationReportJson(const IterationTimingReport& report);

// Incremental cache stamp & --no-restore eligibility helpers (Spec 0223 R1).
[[nodiscard]] std::string computeCookCacheStamp(
    const std::filesystem::path& projectRoot, const atlantis::tools::project_model::ProjectManifest& project,
    const std::filesystem::path& sdkRoot, const atlantis::tools::project_model::SdkManifest& sdk,
    const std::vector<CookStep>& steps, const TextureCookOptions& textureOptions = {});
[[nodiscard]] bool isCookCacheFresh(const std::filesystem::path& cookedOutDir, std::string_view expectedStamp);
[[nodiscard]] bool isNoRestoreEligible(const std::filesystem::path& projectRoot,
                                       const atlantis::tools::project_model::ProjectManifest& project,
                                       const std::filesystem::path& sdkRoot);
[[nodiscard]] std::string computeComponentsCacheStamp(
    const std::filesystem::path& sdkRoot, const atlantis::tools::project_model::SdkManifest& sdk,
    const std::filesystem::path& projectRoot, const std::filesystem::path& cookedCatalog,
    const std::filesystem::path& schemaAssembly);
[[nodiscard]] bool isComponentsCacheFresh(const std::filesystem::path& projectRoot,
                                          const std::filesystem::path& stageRoot,
                                          const std::filesystem::path& manifestOut,
                                          std::string_view expectedStamp);
[[nodiscard]] std::string computeUiCacheStamp(const std::filesystem::path& sdkRoot,
                                              const atlantis::tools::project_model::SdkManifest& sdk,
                                              const std::filesystem::path& projectRoot);
[[nodiscard]] bool isUiCacheFresh(const std::filesystem::path& uiOutDir, std::string_view expectedStamp);
[[nodiscard]] std::string computeAnimCacheStamp(const std::filesystem::path& sdkRoot,
                                                const atlantis::tools::project_model::SdkManifest& sdk,
                                                const std::filesystem::path& projectRoot);
[[nodiscard]] bool isAnimCacheFresh(const std::filesystem::path& animOutDir, std::string_view expectedStamp);
[[nodiscard]] std::string computeVfxCacheStamp(const std::filesystem::path& sdkRoot,
                                               const atlantis::tools::project_model::SdkManifest& sdk,
                                               const std::filesystem::path& projectRoot);
[[nodiscard]] bool isVfxCacheFresh(const std::filesystem::path& vfxOutDir, std::string_view expectedStamp);
[[nodiscard]] std::optional<std::string> findForbiddenPublishedAuthoringBinary(const std::filesystem::path& rootDir);

// Stages declared ProjectManifest::runtimeData entries into a package root (Spec 0373 R1 / ADR 0403 D1).
[[nodiscard]] atlantis::Result<std::vector<std::string>, std::string> stageProjectRuntimeData(
    const std::filesystem::path& projectRoot,
    const atlantis::tools::project_model::ProjectManifest& project,
    const std::filesystem::path& packageRoot);
// Computes deterministic SHA-256 content stamp over staged package assets, shaders, cooked outputs, and runtimeData.
[[nodiscard]] std::string computePackageContentSha256(
    const std::filesystem::path& packageRoot,
    const std::vector<std::string>& runtimeDataFiles = {});

// Plans offline asset-cook steps from a project's committed asset_catalog.txt (including content/ gltf_import).
[[nodiscard]] atlantis::Result<std::vector<CookStep>, std::string> buildCookPlan(
    const std::filesystem::path& projectRoot, const atlantis::tools::project_model::ProjectManifest& manifest);

// Resolves --color-space for a standalone assets/ texture entry (Spec 0240 R2).
// Returns "" when --color-space must be omitted (.dds), "srgb", or "unorm".
[[nodiscard]] atlantis::Result<std::string, std::string> resolveStandaloneTextureColorSpace(
    std::string_view logicalPath, bool referencedAsColor, bool referencedAsData);

// Validates a binary GLB 2.0 container and extracts chunk 0's UTF-8 JSON bytes (Spec 0240 R4).
[[nodiscard]] atlantis::Result<std::string, std::string> extractGlbJsonChunk(std::string_view fileBytes);

// Scaffolds a new project from a template directory into an empty target directory.
[[nodiscard]] atlantis::Result<std::filesystem::path, std::string> scaffoldProjectFromTemplate(
    const std::filesystem::path& templateDir, const std::filesystem::path& outputDir, std::string_view projectName,
    const atlantis::tools::project_model::SemVer& engineVersion,
    const atlantis::tools::project_model::SdkManifest* sdk = nullptr);

// Executes a parsed CLI command using sibling/env/--sdk discovery and writes diagnostics to out/err.
[[nodiscard]] int runProjectCli(const ParsedCommand& command, const std::filesystem::path& executablePath,
                                std::ostream& out, std::ostream& err);

}  // namespace atlantis::tools::project_cli
