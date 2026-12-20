#include "font_baker.h"

#include <fstream>
#include <iostream>
#include <sstream>

int main(int argc, char** argv) {
  using namespace atlantis::tools::font_baker;
  FontBakeConfig cfg;
  std::filesystem::path charsetPath;
  for (int i = 1; i < argc; ++i) {
    std::string_view arg = argv[i];
    auto next = [&]() -> std::string { return (i + 1 < argc) ? std::string(argv[++i]) : std::string(); };
    if (arg == "--font") cfg.fontPath = next();
    else if (arg == "--out") cfg.outDir = next();
    else if (arg == "--name") cfg.name = next();
    else if (arg == "--license") cfg.license = next();
    else if (arg == "--size") cfg.pixelSize = std::stof(next());
    else if (arg == "--atlas") {
      const auto dim = static_cast<std::uint32_t>(std::stoul(next()));
      cfg.atlasWidth = dim;
      cfg.atlasHeight = dim;
    } else if (arg == "--charset") charsetPath = next();
    else if (arg == "--synthetic") cfg.synthetic = true;
  }

  if (!charsetPath.empty()) {
    std::ifstream in(charsetPath, std::ios::binary);
    if (!in) {
      std::cerr << "Failed reading charset file: " << charsetPath.string() << "\n";
      return 1;
    }
    std::ostringstream ss;
    ss << in.rdbuf();
    cfg.codepoints = collectCharsetCodepoints(ss.str(), true);
  }

  auto res = bakeFont(cfg);
  if (res.isErr()) {
    std::cerr << "atlantis_font_baker error: " << res.error().message << "\n";
    return 1;
  }
  std::cout << "{\"ok\":true,\"manifest\":\"" << res.value().manifestPath.generic_string() << "\",\"glyphs\":"
            << res.value().bakedGlyphCount << ",\"missing\":" << res.value().missingCodepoints.size()
            << ",\"sha256\":\"" << res.value().sha256 << "\"}\n";
  return 0;
}
