#include <catch2/catch_test_macros.hpp>

#include <array>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

// Spec 0196 / ADR 0237 D3: Atlantis::Renderer depends ONLY on Atlantis::Core,
// Atlantis::RHI, and Atlantis::RenderGraph -- zero Platform, VulkanBackend,
// Vulkan, OS windowing, World, AssetSystem, ShaderSystem, Connection, or
// Runtime includes. Simultaneously, src/runtime/ may never include any private
// header under src/renderer/src/, and tests/runtime/ may never include private
// Deferred headers (only the two historical white-box PBR push-constant layout
// reflection tests from Plans 0023/0035 are allowlisted).

namespace {

constexpr std::array<const char*, 12> kForbiddenRendererIncludes = {
    "atlantis/platform/",    "atlantis/vulkan_backend/", "atlantis/world/",
    "atlantis/asset_system/", "atlantis/shader_system/", "atlantis/connection/",
    "atlantis/runtime/",     "atlantis/authoring/",      "vulkan/",
    "windows.h",             "Windows.h",                "android/",
};

constexpr std::array<const char*, 3> kForbiddenRuntimePrivateRendererIncludes = {
    "renderer/src/",
    "deferred_opaque_probe.h",
    "deferred_frame_detail.h",
};

[[nodiscard]] bool isAllowlistedPbrPushConstantTestInclude(const std::filesystem::path& file,
                                                           const std::string& line) {
  const auto name = file.filename().string();
  if (name != "pbr_reflection_cross_check_tests.cpp" && name != "pbr_render_gpu_tests.cpp") return false;
  return line.find("pbr_push_constants.h") != std::string::npos ||
         line.find("pbr_clearcoat_push_constants.h") != std::string::npos ||
         line.find("pbr_sheen_push_constants.h") != std::string::npos ||
         line.find("pbr_anisotropic_push_constants.h") != std::string::npos;
}

template <std::size_t N>
[[nodiscard]] std::vector<std::string> scanForbiddenIncludes(
    const std::filesystem::path& root, const std::array<const char*, N>& patterns, bool allowPbrWhiteboxTests = false) {
  std::vector<std::string> violations;
  for (const auto& entry : std::filesystem::recursive_directory_iterator(root)) {
    if (!entry.is_regular_file()) continue;
    const auto ext = entry.path().extension();
    if (ext != ".h" && ext != ".cpp") continue;
    std::ifstream in(entry.path());
    std::string line;
    int lineNo = 0;
    while (std::getline(in, line)) {
      ++lineNo;
      const auto hashPos = line.find('#');
      if (hashPos == std::string::npos) continue;
      if (line.find("include", hashPos) == std::string::npos) continue;
      for (const char* pattern : patterns) {
        if (line.find(pattern) != std::string::npos) {
          if (allowPbrWhiteboxTests && isAllowlistedPbrPushConstantTestInclude(entry.path(), line)) break;
          violations.push_back(entry.path().string() + ":" + std::to_string(lineNo) + ": " + line);
          break;
        }
      }
    }
  }
  return violations;
}

[[nodiscard]] std::string formatViolations(const std::vector<std::string>& violations) {
  std::string out;
  for (const auto& v : violations) {
    out += v;
    out += '\n';
  }
  return out;
}

}  // namespace

TEST_CASE("Renderer sources depend only on Core, RHI, and RenderGraph", "[renderer][boundary]") {
  const std::filesystem::path root{ATLANTIS_RENDERER_SOURCE_DIR};
  REQUIRE(std::filesystem::exists(root));
  const auto violations = scanForbiddenIncludes(root, kForbiddenRendererIncludes);
  INFO(formatViolations(violations));
  REQUIRE(violations.empty());
}

TEST_CASE("Runtime sources never include private src/renderer/src headers", "[renderer][boundary]") {
  const std::filesystem::path runtimeRoot{ATLANTIS_RUNTIME_SOURCE_DIR};
  const std::filesystem::path runtimeTestsRoot{ATLANTIS_RUNTIME_TEST_DIR};
  REQUIRE(std::filesystem::exists(runtimeRoot));
  REQUIRE(std::filesystem::exists(runtimeTestsRoot));

  auto violations = scanForbiddenIncludes(runtimeRoot, kForbiddenRuntimePrivateRendererIncludes, false);
  auto testViolations = scanForbiddenIncludes(runtimeTestsRoot, kForbiddenRuntimePrivateRendererIncludes, true);
  violations.insert(violations.end(), testViolations.begin(), testViolations.end());
  INFO(formatViolations(violations));
  REQUIRE(violations.empty());
}
