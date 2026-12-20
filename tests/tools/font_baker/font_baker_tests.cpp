#include "font_baker.h"

#include <catch2/catch_test_macros.hpp>

#include <filesystem>
#include <fstream>
#include <string>

namespace fs = std::filesystem;
using namespace atlantis::tools::font_baker;

TEST_CASE("collectCharsetCodepoints decodes ASCII and UTF-8 CJK deduplicated", "[font_baker]") {
  const std::string text = "\xE5\x89\xA9\xE4\xBD\x99\xE6\xA3\x80\xE6\x9F\xA5\xE7\x82\xB9\xE3\x80\x82";  // 剩余检查点。
  const auto cps = collectCharsetCodepoints(text, true);
  REQUIRE(cps.size() == (126u - 32u + 1u) + 6u);
  REQUIRE(std::find(cps.begin(), cps.end(), 0x5269u) != cps.end());  // 剩
  REQUIRE(std::find(cps.begin(), cps.end(), 0x3002u) != cps.end());  // 。
}

TEST_CASE("bakeFont synthetic font is deterministic and emits valid afont + PNG", "[font_baker]") {
  const fs::path dir = fs::temp_directory_path() / "atlantis_font_baker_test";
  std::error_code ec;
  fs::remove_all(dir, ec);

  FontBakeConfig cfg;
  cfg.outDir = dir;
  cfg.name = "ui_test";
  cfg.license = "MIT-Synthetic-Test";
  cfg.pixelSize = 20.0f;
  cfg.atlasWidth = 256;
  cfg.atlasHeight = 256;
  cfg.synthetic = true;
  cfg.codepoints = collectCharsetCodepoints("\xE5\x89\xA9\xE4\xBD\x99\xE6\xA3\x80\xE6\x9F\xA5\xE7\x82\xB9\xE3\x80\x82", true);

  auto r1 = bakeFont(cfg);
  REQUIRE(r1.isOk());
  REQUIRE(fs::exists(r1.value().manifestPath));
  REQUIRE(!r1.value().pagePaths.empty());
  REQUIRE(fs::exists(r1.value().pagePaths[0]));
  REQUIRE(r1.value().bakedGlyphCount == cfg.codepoints.size());

  auto r2 = bakeFont(cfg);
  REQUIRE(r2.isOk());
  REQUIRE(r1.value().sha256 == r2.value().sha256);

  fs::remove_all(dir, ec);
}
