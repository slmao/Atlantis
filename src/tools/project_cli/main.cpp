#include <atlantis/tools/project_cli/project_cli.h>

#include "src/process_util.h"

#include <iostream>
#include <string_view>
#include <vector>

int main(int argc, char** argv) {
  std::vector<std::string_view> args;
  args.reserve(argc > 1 ? static_cast<std::size_t>(argc - 1) : 0);
  for (int i = 1; i < argc; ++i) args.emplace_back(argv[i]);

  const auto parsed = atlantis::tools::project_cli::parseProjectCliArgs(args);
  if (parsed.isErr()) {
    std::cerr << "atlantis_project: " << parsed.error() << "\n\n" << atlantis::tools::project_cli::usageText();
    return atlantis::tools::project_cli::kExitUsageOrConfigError;
  }

  const auto exe = atlantis::tools::project_cli::detail::currentExecutablePath();
  return atlantis::tools::project_cli::runProjectCli(parsed.value(), exe.value_or(std::filesystem::path{}), std::cout,
                                                     std::cerr);
}
