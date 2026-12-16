#pragma once

#include <cstdint>
#include <optional>
#include <string>
#include <string_view>

namespace atlantis::tools::project_model {

// Strict MAJOR.MINOR.PATCH semantic version without pre-release or build suffixes.
struct SemVer {
  std::uint32_t major = 0;
  std::uint32_t minor = 0;
  std::uint32_t patch = 0;

  friend bool operator==(const SemVer&, const SemVer&) = default;
};

[[nodiscard]] std::optional<SemVer> parseSemVer(std::string_view text) noexcept;
[[nodiscard]] std::string toString(const SemVer& version);
// True when SDK shares major version and is >= project version (ADR 0244).
[[nodiscard]] bool isEngineVersionCompatible(const SemVer& sdkVersion, const SemVer& projectVersion) noexcept;
// True for non-empty forward-slash relative paths without drive prefixes or dot segments.
[[nodiscard]] bool isSafeRelativePath(std::string_view text) noexcept;

}  // namespace atlantis::tools::project_model
