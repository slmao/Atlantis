#pragma once

#include <atlantis/result.h>

#include <cstdint>
#include <filesystem>
#include <string>
#include <vector>

namespace atlantis::tools::font_baker {

struct FontBakeConfig {
  std::filesystem::path fontPath;
  std::filesystem::path outDir;
  std::string name;
  std::string license = "unspecified";
  float pixelSize = 24.0f;
  std::uint32_t atlasWidth = 512;
  std::uint32_t atlasHeight = 512;
  std::uint32_t padding = 2;
  std::vector<std::uint32_t> codepoints;
  bool synthetic = false;
};

struct FontBakeResult {
  std::filesystem::path manifestPath;
  std::vector<std::filesystem::path> pagePaths;
  std::uint32_t bakedGlyphCount = 0;
  std::vector<std::uint32_t> missingCodepoints;
  std::string sha256;
};

struct FontBakeError {
  std::string message;
};

// Decodes UTF-8 text into sorted, deduplicated Unicode scalar values (always includes printable ASCII 32..126).
[[nodiscard]] std::vector<std::uint32_t> collectCharsetCodepoints(const std::string& utf8Text, bool includeAscii = true);

// Bakes TTF/OTF (or deterministic synthetic test font) into atlantis.afont/1 JSON + RGBA8 PNG atlas page(s).
[[nodiscard]] atlantis::Result<FontBakeResult, FontBakeError> bakeFont(const FontBakeConfig& config);

}  // namespace atlantis::tools::font_baker
