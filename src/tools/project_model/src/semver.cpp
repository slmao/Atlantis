#include <atlantis/tools/project_model/semver.h>

#include <limits>

namespace atlantis::tools::project_model {

namespace {

[[nodiscard]] bool parseComponent(std::string_view part, std::uint32_t& out) noexcept {
  if (part.empty()) return false;
  if (part.size() > 1 && part.front() == '0') return false;
  std::uint64_t value = 0;
  for (const char c : part) {
    if (c < '0' || c > '9') return false;
    value = value * 10u + static_cast<std::uint64_t>(c - '0');
    if (value > std::numeric_limits<std::uint32_t>::max()) return false;
  }
  out = static_cast<std::uint32_t>(value);
  return true;
}

}  // namespace

std::optional<SemVer> parseSemVer(std::string_view text) noexcept {
  const std::size_t firstDot = text.find('.');
  if (firstDot == std::string_view::npos) return std::nullopt;
  const std::size_t secondDot = text.find('.', firstDot + 1);
  if (secondDot == std::string_view::npos) return std::nullopt;
  if (text.find('.', secondDot + 1) != std::string_view::npos) return std::nullopt;

  SemVer version;
  if (!parseComponent(text.substr(0, firstDot), version.major)) return std::nullopt;
  if (!parseComponent(text.substr(firstDot + 1, secondDot - firstDot - 1), version.minor)) return std::nullopt;
  if (!parseComponent(text.substr(secondDot + 1), version.patch)) return std::nullopt;
  return version;
}

std::string toString(const SemVer& version) {
  return std::to_string(version.major) + "." + std::to_string(version.minor) + "." + std::to_string(version.patch);
}

bool isEngineVersionCompatible(const SemVer& sdkVersion, const SemVer& projectVersion) noexcept {
  if (sdkVersion.major != projectVersion.major) return false;
  if (sdkVersion.minor != projectVersion.minor) return sdkVersion.minor > projectVersion.minor;
  return sdkVersion.patch >= projectVersion.patch;
}

bool isSafeRelativePath(std::string_view text) noexcept {
  if (text.empty()) return false;
  if (text.front() == '/' || text.front() == '\\' || text.back() == '/') return false;
  if (text.find('\\') != std::string_view::npos) return false;
  if (text.find(':') != std::string_view::npos) return false;

  std::size_t start = 0;
  while (start < text.size()) {
    const std::size_t slash = text.find('/', start);
    const std::string_view segment =
        slash == std::string_view::npos ? text.substr(start) : text.substr(start, slash - start);
    if (segment.empty() || segment == "." || segment == "..") return false;
    if (slash == std::string_view::npos) break;
    start = slash + 1;
  }
  return true;
}

}  // namespace atlantis::tools::project_model
