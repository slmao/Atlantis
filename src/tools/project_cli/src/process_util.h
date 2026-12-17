#pragma once

#include <filesystem>
#include <optional>
#include <string>
#include <utility>
#include <vector>

namespace atlantis::tools::project_cli::detail {

struct ProcessResult {
  bool started = false;
  int exitCode = -1;
  std::string output;
  std::string launchError;
};

// Runs a child process with optional env overrides; captures combined stdout/stderr when captureOutput is true.
[[nodiscard]] ProcessResult runChildProcess(const std::filesystem::path& executable,
                                            const std::vector<std::string>& args,
                                            const std::filesystem::path& workingDir,
                                            const std::vector<std::pair<std::string, std::string>>& envOverrides,
                                            bool captureOutput);

[[nodiscard]] std::optional<std::filesystem::path> currentExecutablePath();
[[nodiscard]] std::optional<std::string> getEnvVar(const char* name);

}  // namespace atlantis::tools::project_cli::detail
