#include <catch2/catch_test_macros.hpp>

#include <array>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

// Spec 0344 R2 / ADR 0378 D2: Atlantis::Physics depends on Atlantis::Core only,
// and its public headers must never expose Jolt, graphics, platform, world, or OS headers.

namespace {

constexpr std::array<const char*, 12> kForbiddenPublicIncludePrefixes = {
    "Jolt/",
    "atlantis/rhi/",
    "atlantis/renderer/",
    "atlantis/render_graph/",
    "atlantis/shader_system/",
    "atlantis/platform/",
    "atlantis/vulkan_backend/",
    "atlantis/asset_system/",
    "atlantis/world/",
    "atlantis/runtime/",
    "vulkan/",
    "windows.h",
};

constexpr std::array<const char*, 10> kForbiddenSourceIncludePrefixes = {
    "atlantis/rhi/",
    "atlantis/renderer/",
    "atlantis/render_graph/",
    "atlantis/shader_system/",
    "atlantis/platform/",
    "atlantis/vulkan_backend/",
    "atlantis/asset_system/",
    "atlantis/world/",
    "atlantis/runtime/",
    "vulkan/",
};

template <std::size_t N>
[[nodiscard]] std::vector<std::string> scanForbiddenIncludes(
    const std::filesystem::path& file, const std::array<const char*, N>& prefixes) {
  std::ifstream in(file);
  std::vector<std::string> hits;
  std::string line;
  while (std::getline(in, line)) {
    const auto hashPos = line.find('#');
    if (hashPos == std::string::npos) continue;
    if (line.find("include", hashPos) == std::string::npos) continue;
    for (const char* prefix : prefixes) {
      if (line.find(prefix) != std::string::npos) {
        hits.push_back(line);
        break;
      }
    }
  }
  return hits;
}

}  // namespace

TEST_CASE("Physics public headers expose zero Jolt/graphics/platform/world headers", "[physics][module_boundary]") {
  const std::filesystem::path includeRoot = std::filesystem::path{ATLANTIS_PHYSICS_SOURCE_DIR} / "include";
  REQUIRE(std::filesystem::exists(includeRoot));

  std::vector<std::string> violations;
  for (const auto& entry : std::filesystem::recursive_directory_iterator(includeRoot)) {
    if (!entry.is_regular_file()) continue;
    if (entry.path().extension() != ".h") continue;
    for (const auto& hit : scanForbiddenIncludes(entry.path(), kForbiddenPublicIncludePrefixes)) {
      violations.push_back(entry.path().string() + ": " + hit);
    }
  }

  std::string text;
  for (const auto& v : violations) {
    text += v;
    text += '\n';
  }
  INFO(text);
  REQUIRE(violations.empty());
}

TEST_CASE("Physics implementation sources include no rendering/platform/world/vulkan headers",
          "[physics][module_boundary]") {
  const std::filesystem::path srcRoot = std::filesystem::path{ATLANTIS_PHYSICS_SOURCE_DIR} / "src";
  REQUIRE(std::filesystem::exists(srcRoot));

  std::vector<std::string> violations;
  for (const auto& entry : std::filesystem::recursive_directory_iterator(srcRoot)) {
    if (!entry.is_regular_file()) continue;
    const auto ext = entry.path().extension();
    if (ext != ".h" && ext != ".cpp") continue;
    for (const auto& hit : scanForbiddenIncludes(entry.path(), kForbiddenSourceIncludePrefixes)) {
      violations.push_back(entry.path().string() + ": " + hit);
    }
  }

  std::string text;
  for (const auto& v : violations) {
    text += v;
    text += '\n';
  }
  INFO(text);
  REQUIRE(violations.empty());
}
