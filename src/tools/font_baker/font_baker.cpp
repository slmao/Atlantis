#include "font_baker.h"

#define STBTT_STATIC
#define STB_TRUETYPE_IMPLEMENTATION
#define STB_IMAGE_WRITE_STATIC
#define STB_IMAGE_WRITE_IMPLEMENTATION
#if defined(_MSC_VER)
#pragma warning(push, 0)
#elif defined(__clang__)
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Weverything"
#endif
#include <stb_image_write.h>
#include <stb_truetype.h>
#if defined(_MSC_VER)
#pragma warning(pop)
#elif defined(__clang__)
#pragma clang diagnostic pop
#endif

#include <algorithm>
#include <array>
#include <cmath>
#include <fstream>
#include <iomanip>
#include <sstream>

namespace atlantis::tools::font_baker {

namespace {

struct BakedGlyph {
  std::uint32_t codepoint = 0;
  std::uint32_t page = 0;
  float u0 = 0.0f;
  float v0 = 0.0f;
  float u1 = 0.0f;
  float v1 = 0.0f;
  float width = 0.0f;
  float height = 0.0f;
  float bearingX = 0.0f;
  float bearingY = 0.0f;
  float advance = 0.0f;
};

struct AtlasPage {
  std::uint32_t width = 0;
  std::uint32_t height = 0;
  std::uint32_t cursorX = 0;
  std::uint32_t cursorY = 0;
  std::uint32_t rowHeight = 0;
  std::vector<std::uint8_t> rgba;
};

AtlasPage makePage(std::uint32_t w, std::uint32_t h, bool reserveWhitePixel) {
  AtlasPage page;
  page.width = w;
  page.height = h;
  page.rgba.assign(static_cast<std::size_t>(w) * h * 4u, 0u);
  if (reserveWhitePixel && w > 0 && h > 0) {
    // Reserve (0,0) as solid opaque white for untextured UI quads.
    page.rgba[0] = 255u;
    page.rgba[1] = 255u;
    page.rgba[2] = 255u;
    page.rgba[3] = 255u;
    page.cursorX = 2u;
    page.rowHeight = 2u;
  }
  return page;
}

bool tryPack(AtlasPage& page, std::uint32_t bw, std::uint32_t bh, std::uint32_t pad, std::uint32_t& outX,
             std::uint32_t& outY) {
  const std::uint32_t needW = bw + pad;
  const std::uint32_t needH = bh + pad;
  if (needW > page.width || needH > page.height) return false;
  if (page.cursorX + needW > page.width) {
    page.cursorX = pad;
    page.cursorY += page.rowHeight + pad;
    page.rowHeight = 0;
  }
  if (page.cursorY + needH > page.height) return false;
  outX = page.cursorX;
  outY = page.cursorY;
  page.cursorX += needW;
  page.rowHeight = std::max(page.rowHeight, bh);
  return true;
}

void blitAlphaMask(AtlasPage& page, std::uint32_t dstX, std::uint32_t dstY, const std::uint8_t* alpha,
                   std::uint32_t bw, std::uint32_t bh) {
  for (std::uint32_t y = 0; y < bh; ++y) {
    for (std::uint32_t x = 0; x < bw; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(dstY + y) * page.width + (dstX + x)) * 4u;
      page.rgba[idx + 0] = 255u;
      page.rgba[idx + 1] = 255u;
      page.rgba[idx + 2] = 255u;
      page.rgba[idx + 3] = alpha[static_cast<std::size_t>(y) * bw + x];
    }
  }
}

std::vector<std::uint8_t> makeTofuBitmap(std::uint32_t w, std::uint32_t h) {
  std::vector<std::uint8_t> mask(static_cast<std::size_t>(w) * h, 0u);
  for (std::uint32_t y = 0; y < h; ++y) {
    for (std::uint32_t x = 0; x < w; ++x) {
      if (x == 0 || y == 0 || x + 1 == w || y + 1 == h) mask[static_cast<std::size_t>(y) * w + x] = 255u;
    }
  }
  return mask;
}

// Deterministic synthetic glyph bitmap for zero-external-TTF unit/CI fixtures.
std::vector<std::uint8_t> makeSyntheticGlyphBitmap(std::uint32_t cp, std::uint32_t w, std::uint32_t h) {
  std::vector<std::uint8_t> mask(static_cast<std::size_t>(w) * h, 0u);
  if (cp == 0x20u) return mask;
  const std::uint32_t hash = cp * 2654435761u;
  for (std::uint32_t y = 0; y < h; ++y) {
    for (std::uint32_t x = 0; x < w; ++x) {
      const bool border = (x == 0 || y == 0 || x + 1 == w || y + 1 == h);
      const bool diag = ((x + y + (hash & 7u)) % 3u == 0u);
      if (border || (x > 1 && y > 1 && x + 2 < w && y + 2 < h && diag)) {
        mask[static_cast<std::size_t>(y) * w + x] = 255u;
      }
    }
  }
  return mask;
}

// Pure-C++20 SHA-256 (FIPS 180-4) for deterministic .afont content digests.
std::string sha256Hex(const std::string& input) {
  static constexpr std::array<std::uint32_t, 64> k = {
      0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
      0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
      0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
      0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
      0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
      0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
      0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
      0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u};
  auto rotr = [](std::uint32_t x, std::uint32_t n) { return (x >> n) | (x << (32u - n)); };
  std::vector<std::uint8_t> data(input.begin(), input.end());
  const std::uint64_t bitLen = static_cast<std::uint64_t>(data.size()) * 8u;
  data.push_back(0x80u);
  while ((data.size() % 64u) != 56u) data.push_back(0u);
  for (int i = 7; i >= 0; --i) data.push_back(static_cast<std::uint8_t>((bitLen >> (i * 8)) & 0xffu));

  std::array<std::uint32_t, 8> h = {0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au,
                                    0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u};
  for (std::size_t off = 0; off < data.size(); off += 64u) {
    std::array<std::uint32_t, 64> w{};
    for (std::size_t i = 0; i < 16u; ++i) {
      w[i] = (static_cast<std::uint32_t>(data[off + i * 4u]) << 24u) |
             (static_cast<std::uint32_t>(data[off + i * 4u + 1u]) << 16u) |
             (static_cast<std::uint32_t>(data[off + i * 4u + 2u]) << 8u) |
             static_cast<std::uint32_t>(data[off + i * 4u + 3u]);
    }
    for (std::size_t i = 16u; i < 64u; ++i) {
      const std::uint32_t s0 = rotr(w[i - 15u], 7u) ^ rotr(w[i - 15u], 18u) ^ (w[i - 15u] >> 3u);
      const std::uint32_t s1 = rotr(w[i - 2u], 17u) ^ rotr(w[i - 2u], 19u) ^ (w[i - 2u] >> 10u);
      w[i] = w[i - 16u] + s0 + w[i - 7u] + s1;
    }
    std::uint32_t a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
    for (std::size_t i = 0; i < 64u; ++i) {
      const std::uint32_t S1 = rotr(e, 6u) ^ rotr(e, 11u) ^ rotr(e, 25u);
      const std::uint32_t ch = (e & f) ^ ((~e) & g);
      const std::uint32_t t1 = hh + S1 + ch + k[i] + w[i];
      const std::uint32_t S0 = rotr(a, 2u) ^ rotr(a, 13u) ^ rotr(a, 22u);
      const std::uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
      const std::uint32_t t2 = S0 + maj;
      hh = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
    }
    h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
  }
  std::ostringstream oss;
  oss << std::hex << std::setfill('0');
  for (std::uint32_t v : h) oss << std::setw(8) << v;
  return oss.str();
}

std::string jsonEscape(const std::string& s) {
  std::string out;
  out.reserve(s.size() + 4);
  for (char c : s) {
    if (c == '\\') out += "\\\\";
    else if (c == '"') out += "\\\"";
    else if (c == '\n') out += "\\n";
    else if (c == '\r') out += "\\r";
    else if (c == '\t') out += "\\t";
    else out.push_back(c);
  }
  return out;
}

void writeGlyphJson(std::ostringstream& oss, const BakedGlyph& g) {
  oss << "{\"cp\":" << g.codepoint << ",\"page\":" << g.page << ",\"uv\":[" << g.u0 << "," << g.v0 << "," << g.u1
      << "," << g.v1 << "],\"size\":[" << g.width << "," << g.height << "],\"bearing\":[" << g.bearingX << ","
      << g.bearingY << "],\"advance\":" << g.advance << "}";
}

}  // namespace

std::vector<std::uint32_t> collectCharsetCodepoints(const std::string& utf8Text, bool includeAscii) {
  std::vector<std::uint32_t> cps;
  if (includeAscii) {
    for (std::uint32_t c = 32u; c <= 126u; ++c) cps.push_back(c);
  }
  std::size_t i = 0;
  const std::size_t n = utf8Text.size();
  while (i < n) {
    const auto b0 = static_cast<std::uint8_t>(utf8Text[i]);
    std::uint32_t cp = 0;
    std::size_t len = 1;
    if ((b0 & 0x80u) == 0u) {
      cp = b0;
    } else if ((b0 & 0xE0u) == 0xC0u && i + 1 < n) {
      cp = ((b0 & 0x1Fu) << 6u) | (static_cast<std::uint8_t>(utf8Text[i + 1]) & 0x3Fu);
      len = 2;
    } else if ((b0 & 0xF0u) == 0xE0u && i + 2 < n) {
      cp = ((b0 & 0x0Fu) << 12u) | ((static_cast<std::uint8_t>(utf8Text[i + 1]) & 0x3Fu) << 6u) |
           (static_cast<std::uint8_t>(utf8Text[i + 2]) & 0x3Fu);
      len = 3;
    } else if ((b0 & 0xF8u) == 0xF0u && i + 3 < n) {
      cp = ((b0 & 0x07u) << 18u) | ((static_cast<std::uint8_t>(utf8Text[i + 1]) & 0x3Fu) << 12u) |
           ((static_cast<std::uint8_t>(utf8Text[i + 2]) & 0x3Fu) << 6u) |
           (static_cast<std::uint8_t>(utf8Text[i + 3]) & 0x3Fu);
      len = 4;
    }
    if (cp >= 32u) cps.push_back(cp);
    i += len;
  }
  std::sort(cps.begin(), cps.end());
  cps.erase(std::unique(cps.begin(), cps.end()), cps.end());
  return cps;
}

atlantis::Result<FontBakeResult, FontBakeError> bakeFont(const FontBakeConfig& config) {
  using R = atlantis::Result<FontBakeResult, FontBakeError>;
  if (config.name.empty()) return R::Err({"Font bake requires a non-empty name."});
  if (!std::isfinite(config.pixelSize) || config.pixelSize < 4.0f) return R::Err({"pixelSize must be >= 4."});
  if (config.atlasWidth < 64u || config.atlasHeight < 64u) return R::Err({"Atlas dimensions must be >= 64."});

  std::vector<std::uint8_t> ttfBytes;
  stbtt_fontinfo fontInfo{};
  float scale = 1.0f;
  float ascent = config.pixelSize * 0.8f;
  float descent = -config.pixelSize * 0.2f;
  float lineHeight = config.pixelSize * 1.2f;

  if (!config.synthetic) {
    std::ifstream in(config.fontPath, std::ios::binary);
    if (!in) return R::Err({"Failed to open font file: " + config.fontPath.string()});
    ttfBytes.assign(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
    if (ttfBytes.empty() || !stbtt_InitFont(&fontInfo, ttfBytes.data(), stbtt_GetFontOffsetForIndex(ttfBytes.data(), 0)))
      return R::Err({"Invalid TTF/OTF font data: " + config.fontPath.string()});
    scale = stbtt_ScaleForPixelHeight(&fontInfo, config.pixelSize);
    int rawAsc = 0, rawDesc = 0, rawGap = 0;
    stbtt_GetFontVMetrics(&fontInfo, &rawAsc, &rawDesc, &rawGap);
    ascent = static_cast<float>(rawAsc) * scale;
    descent = static_cast<float>(rawDesc) * scale;
    lineHeight = static_cast<float>(rawAsc - rawDesc + rawGap) * scale;
  }

  std::vector<std::uint32_t> codepoints = config.codepoints;
  if (codepoints.empty()) codepoints = collectCharsetCodepoints("", true);
  else {
    std::sort(codepoints.begin(), codepoints.end());
    codepoints.erase(std::unique(codepoints.begin(), codepoints.end()), codepoints.end());
  }

  std::vector<AtlasPage> pages;
  pages.push_back(makePage(config.atlasWidth, config.atlasHeight, true));

  auto packIntoPages = [&](const std::uint8_t* alpha, std::uint32_t bw, std::uint32_t bh, std::uint32_t& outPage,
                           std::uint32_t& outX, std::uint32_t& outY) -> bool {
    if (bw == 0u || bh == 0u) {
      outPage = 0u; outX = 0u; outY = 0u;
      return true;
    }
    if (!tryPack(pages.back(), bw, bh, config.padding, outX, outY)) {
      pages.push_back(makePage(config.atlasWidth, config.atlasHeight, false));
      if (!tryPack(pages.back(), bw, bh, config.padding, outX, outY)) return false;
    }
    outPage = static_cast<std::uint32_t>(pages.size() - 1u);
    blitAlphaMask(pages.back(), outX, outY, alpha, bw, bh);
    return true;
  };

  // Pack tofu fallback glyph first.
  const auto tofuW = static_cast<std::uint32_t>(std::max(6.0f, std::round(config.pixelSize * 0.6f)));
  const auto tofuH = static_cast<std::uint32_t>(std::max(8.0f, std::round(config.pixelSize * 0.75f)));
  const auto tofuBmp = makeTofuBitmap(tofuW, tofuH);
  std::uint32_t tofuPage = 0, tofuX = 0, tofuY = 0;
  if (!packIntoPages(tofuBmp.data(), tofuW, tofuH, tofuPage, tofuX, tofuY))
    return R::Err({"Atlas too small to hold tofu glyph."});

  BakedGlyph tofuGlyph{
      .codepoint = 0xFFFDu,
      .page = tofuPage,
      .u0 = static_cast<float>(tofuX) / static_cast<float>(config.atlasWidth),
      .v0 = static_cast<float>(tofuY) / static_cast<float>(config.atlasHeight),
      .u1 = static_cast<float>(tofuX + tofuW) / static_cast<float>(config.atlasWidth),
      .v1 = static_cast<float>(tofuY + tofuH) / static_cast<float>(config.atlasHeight),
      .width = static_cast<float>(tofuW),
      .height = static_cast<float>(tofuH),
      .bearingX = 1.0f,
      .bearingY = static_cast<float>(tofuH),
      .advance = static_cast<float>(tofuW) + 2.0f,
  };

  std::vector<BakedGlyph> glyphs;
  std::vector<std::uint32_t> missing;
  for (std::uint32_t cp : codepoints) {
    if (config.synthetic) {
      const bool isWide = cp >= 0x2E80u;
      const auto gw = static_cast<std::uint32_t>(std::round(config.pixelSize * (isWide ? 0.9f : 0.55f)));
      const auto gh = static_cast<std::uint32_t>(std::round(config.pixelSize * 0.8f));
      const auto bmp = makeSyntheticGlyphBitmap(cp, gw, gh);
      std::uint32_t pg = 0, px = 0, py = 0;
      const std::uint32_t packW = (cp == 0x20u) ? 0u : gw;
      const std::uint32_t packH = (cp == 0x20u) ? 0u : gh;
      if (!packIntoPages(bmp.data(), packW, packH, pg, px, py)) return R::Err({"Atlas too small for glyph."});
      glyphs.push_back(BakedGlyph{
          .codepoint = cp,
          .page = pg,
          .u0 = static_cast<float>(px) / static_cast<float>(config.atlasWidth),
          .v0 = static_cast<float>(py) / static_cast<float>(config.atlasHeight),
          .u1 = static_cast<float>(px + packW) / static_cast<float>(config.atlasWidth),
          .v1 = static_cast<float>(py + packH) / static_cast<float>(config.atlasHeight),
          .width = static_cast<float>(packW),
          .height = static_cast<float>(packH),
          .bearingX = 0.0f,
          .bearingY = static_cast<float>(packH),
          .advance = static_cast<float>(gw) + (isWide ? 1.0f : 1.0f),
      });
      continue;
    }

    const int glyphIdx = stbtt_FindGlyphIndex(&fontInfo, static_cast<int>(cp));
    if (glyphIdx == 0) {
      missing.push_back(cp);
      continue;
    }
    int adv = 0, lsb = 0;
    stbtt_GetGlyphHMetrics(&fontInfo, glyphIdx, &adv, &lsb);
    int bw = 0, bh = 0, xoff = 0, yoff = 0;
    std::uint8_t* bmp = stbtt_GetGlyphBitmap(&fontInfo, scale, scale, glyphIdx, &bw, &bh, &xoff, &yoff);
    std::uint32_t pg = 0, px = 0, py = 0;
    const bool packed = packIntoPages(bmp, static_cast<std::uint32_t>(std::max(0, bw)),
                                      static_cast<std::uint32_t>(std::max(0, bh)), pg, px, py);
    if (bmp != nullptr) stbtt_FreeBitmap(bmp, nullptr);
    if (!packed) return R::Err({"Atlas too small for glyph."});
    glyphs.push_back(BakedGlyph{
        .codepoint = cp,
        .page = pg,
        .u0 = static_cast<float>(px) / static_cast<float>(config.atlasWidth),
        .v0 = static_cast<float>(py) / static_cast<float>(config.atlasHeight),
        .u1 = static_cast<float>(px + static_cast<std::uint32_t>(std::max(0, bw))) / static_cast<float>(config.atlasWidth),
        .v1 = static_cast<float>(py + static_cast<std::uint32_t>(std::max(0, bh))) / static_cast<float>(config.atlasHeight),
        .width = static_cast<float>(std::max(0, bw)),
        .height = static_cast<float>(std::max(0, bh)),
        .bearingX = static_cast<float>(xoff),
        .bearingY = static_cast<float>(-yoff),
        .advance = static_cast<float>(adv) * scale,
    });
  }

  std::error_code ec;
  std::filesystem::create_directories(config.outDir, ec);
  if (ec) return R::Err({"Failed creating output directory: " + ec.message()});

  FontBakeResult result;
  std::vector<std::string> pageRelNames;
  for (std::size_t p = 0; p < pages.size(); ++p) {
    const std::string fileName = config.name + "_page" + std::to_string(p) + ".png";
    const auto pagePath = config.outDir / fileName;
    if (!stbi_write_png(pagePath.string().c_str(), static_cast<int>(pages[p].width), static_cast<int>(pages[p].height),
                        4, pages[p].rgba.data(), static_cast<int>(pages[p].width * 4u)))
      return R::Err({"Failed writing atlas page PNG: " + pagePath.string()});
    pageRelNames.push_back(fileName);
    result.pagePaths.push_back(pagePath);
  }

  std::ostringstream body;
  body.imbue(std::locale::classic());
  body << std::setprecision(9);
  body << "{\"schema\":\"atlantis.afont/1\",\"name\":\"" << jsonEscape(config.name) << "\",\"license\":\""
       << jsonEscape(config.license) << "\",\"pixelSize\":" << config.pixelSize << ",\"ascent\":" << ascent
       << ",\"descent\":" << descent << ",\"lineHeight\":" << lineHeight << ",\"atlasSize\":[" << config.atlasWidth
       << "," << config.atlasHeight << "],\"pages\":[";
  for (std::size_t i = 0; i < pageRelNames.size(); ++i) {
    if (i > 0) body << ",";
    body << "\"" << jsonEscape(pageRelNames[i]) << "\"";
  }
  body << "],\"tofu\":";
  writeGlyphJson(body, tofuGlyph);
  body << ",\"glyphs\":[";
  for (std::size_t i = 0; i < glyphs.size(); ++i) {
    if (i > 0) body << ",";
    writeGlyphJson(body, glyphs[i]);
  }
  body << "],\"missingCodepoints\":[";
  for (std::size_t i = 0; i < missing.size(); ++i) {
    if (i > 0) body << ",";
    body << missing[i];
  }
  body << "]}";

  const std::string bodyStr = body.str();
  result.sha256 = sha256Hex(bodyStr);
  std::string finalJson = bodyStr.substr(0, bodyStr.size() - 1) + ",\"sha256\":\"" + result.sha256 + "\"}\n";

  result.manifestPath = config.outDir / (config.name + ".afont.json");
  std::ofstream out(result.manifestPath, std::ios::binary | std::ios::trunc);
  if (!out) return R::Err({"Failed writing afont manifest: " + result.manifestPath.string()});
  out.write(finalJson.data(), static_cast<std::streamsize>(finalJson.size()));
  out.close();

  result.bakedGlyphCount = static_cast<std::uint32_t>(glyphs.size());
  result.missingCodepoints = std::move(missing);
  return R::Ok(std::move(result));
}

}  // namespace atlantis::tools::font_baker
