#include "physics_cook_command.h"

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/load.h>
#include <atlantis/asset_system/load_texture.h>
#include <atlantis/asset_system/mesh_artifact.h>

#if ATLANTIS_COOKER_HAS_PHYSICS
#include <atlantis/physics/physics_world.h>
#endif

#if defined(_MSC_VER)
#pragma warning(push, 0)
#endif
#include <stb_image.h>
#if defined(_MSC_VER)
#pragma warning(pop)
#endif

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <map>
#include <optional>
#include <set>
#include <sstream>
#include <string>
#include <string_view>
#include <variant>
#include <vector>

namespace atlantis::tools::asset_cooker {

namespace {

namespace fs = std::filesystem;
namespace as = atlantis::asset_system;

// Minimal RFC 6234 SHA-256 (self-contained, portable across Windows/Linux/macOS).
std::array<std::uint8_t, 32> computeSha256(std::span<const std::uint8_t> data) noexcept {
  constexpr std::array<std::uint32_t, 64> k = {
      0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
      0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
      0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
      0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
      0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
      0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
      0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
      0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u};
  auto rotr = [](std::uint32_t x, unsigned n) noexcept { return (x >> n) | (x << (32u - n)); };
  std::array<std::uint32_t, 8> h = {0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au,
                                    0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u};

  const std::uint64_t bitLen = static_cast<std::uint64_t>(data.size()) * 8u;
  std::vector<std::uint8_t> msg(data.begin(), data.end());
  msg.push_back(0x80u);
  while ((msg.size() % 64u) != 56u) msg.push_back(0u);
  for (int i = 7; i >= 0; --i) msg.push_back(static_cast<std::uint8_t>((bitLen >> (i * 8)) & 0xFFu));

  for (std::size_t chunk = 0; chunk < msg.size(); chunk += 64u) {
    std::uint32_t w[64]{};
    for (int i = 0; i < 16; ++i) {
      const std::size_t off = chunk + static_cast<std::size_t>(i) * 4u;
      w[i] = (static_cast<std::uint32_t>(msg[off]) << 24u) | (static_cast<std::uint32_t>(msg[off + 1u]) << 16u) |
             (static_cast<std::uint32_t>(msg[off + 2u]) << 8u) | static_cast<std::uint32_t>(msg[off + 3u]);
    }
    for (int i = 16; i < 64; ++i) {
      const std::uint32_t s0 = rotr(w[i - 15], 7u) ^ rotr(w[i - 15], 18u) ^ (w[i - 15] >> 3u);
      const std::uint32_t s1 = rotr(w[i - 2], 17u) ^ rotr(w[i - 2], 19u) ^ (w[i - 2] >> 10u);
      w[i] = w[i - 16] + s0 + w[i - 7] + s1;
    }
    std::uint32_t a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
    for (int i = 0; i < 64; ++i) {
      const std::uint32_t S1 = rotr(e, 6u) ^ rotr(e, 11u) ^ rotr(e, 25u);
      const std::uint32_t ch = (e & f) ^ ((~e) & g);
      const std::uint32_t temp1 = hh + S1 + ch + k[i] + w[i];
      const std::uint32_t S0 = rotr(a, 2u) ^ rotr(a, 13u) ^ rotr(a, 22u);
      const std::uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
      const std::uint32_t temp2 = S0 + maj;
      hh = g;
      g = f;
      f = e;
      e = d + temp1;
      d = c;
      c = b;
      b = a;
      a = temp1 + temp2;
    }
    h[0] += a;
    h[1] += b;
    h[2] += c;
    h[3] += d;
    h[4] += e;
    h[5] += f;
    h[6] += g;
    h[7] += hh;
  }

  std::array<std::uint8_t, 32> digest{};
  for (int i = 0; i < 8; ++i) {
    digest[static_cast<std::size_t>(i) * 4u + 0u] = static_cast<std::uint8_t>((h[i] >> 24u) & 0xFFu);
    digest[static_cast<std::size_t>(i) * 4u + 1u] = static_cast<std::uint8_t>((h[i] >> 16u) & 0xFFu);
    digest[static_cast<std::size_t>(i) * 4u + 2u] = static_cast<std::uint8_t>((h[i] >> 8u) & 0xFFu);
    digest[static_cast<std::size_t>(i) * 4u + 3u] = static_cast<std::uint8_t>(h[i] & 0xFFu);
  }
  return digest;
}

std::string toHex(std::span<const std::uint8_t> bytes) {
  constexpr char kHex[] = "0123456789abcdef";
  std::string out;
  out.reserve(bytes.size() * 2u);
  for (std::uint8_t b : bytes) {
    out.push_back(kHex[(b >> 4u) & 0xFu]);
    out.push_back(kHex[b & 0xFu]);
  }
  return out;
}

std::string u64Hex(std::uint64_t v) {
  std::array<std::uint8_t, 8> b{};
  for (int i = 0; i < 8; ++i) b[static_cast<std::size_t>(7 - i)] = static_cast<std::uint8_t>((v >> (i * 8)) & 0xFFu);
  return toHex(b);
}

std::string fmtF4(float v) {
  char buf[48]{};
  if (std::fabs(v) < 0.00005f) v = 0.0f;
  std::snprintf(buf, sizeof(buf), "%.4f", static_cast<double>(v));
  return std::string(buf);
}

std::optional<std::vector<std::uint8_t>> readFileBytes(const fs::path& p) {
  std::ifstream in(p, std::ios::binary);
  if (!in) return std::nullopt;
  in.seekg(0, std::ios::end);
  const std::streamoff sz = in.tellg();
  if (sz < 0) return std::nullopt;
  in.seekg(0, std::ios::beg);
  std::vector<std::uint8_t> buf(static_cast<std::size_t>(sz));
  if (sz > 0 && !in.read(reinterpret_cast<char*>(buf.data()), sz)) return std::nullopt;
  return buf;
}

bool writeFileAtomic(const fs::path& dst, std::span<const std::uint8_t> bytes) {
  std::error_code ec;
  fs::create_directories(dst.parent_path(), ec);
  const fs::path tmp = dst.string() + ".tmp";
  {
    std::ofstream out(tmp, std::ios::binary | std::ios::trunc);
    if (!out) return false;
    if (!bytes.empty()) {
      out.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
    }
    if (!out) return false;
  }
  fs::rename(tmp, dst, ec);
  if (ec) {
    fs::remove(dst, ec);
    ec.clear();
    fs::rename(tmp, dst, ec);
  }
  return !ec;
}

// Minimal strict JSON DOM for canonical scene_components_manifest.json and *.components.json.
struct JsonVal {
  using Arr = std::vector<JsonVal>;
  using Obj = std::map<std::string, JsonVal>;
  std::variant<std::nullptr_t, bool, double, std::string, Arr, Obj> v = nullptr;

  [[nodiscard]] const Obj* asObj() const noexcept { return std::get_if<Obj>(&v); }
  [[nodiscard]] const Arr* asArr() const noexcept { return std::get_if<Arr>(&v); }
  [[nodiscard]] const std::string* asStr() const noexcept { return std::get_if<std::string>(&v); }
  [[nodiscard]] std::optional<double> asNum() const noexcept {
    if (const auto* d = std::get_if<double>(&v)) return *d;
    return std::nullopt;
  }
  [[nodiscard]] const JsonVal* find(std::string_view key) const noexcept {
    const Obj* o = asObj();
    if (o == nullptr) return nullptr;
    const auto it = o->find(std::string(key));
    return it != o->end() ? &it->second : nullptr;
  }
};

class JsonParser {
 public:
  explicit JsonParser(std::string_view text) noexcept : s_(text) {}

  std::optional<JsonVal> parse() {
    skipWs();
    auto val = parseValue();
    skipWs();
    if (!val || pos_ != s_.size()) return std::nullopt;
    return val;
  }

 private:
  void skipWs() noexcept {
    while (pos_ < s_.size() && (s_[pos_] == ' ' || s_[pos_] == '\t' || s_[pos_] == '\r' || s_[pos_] == '\n')) ++pos_;
  }

  std::optional<JsonVal> parseValue() {
    skipWs();
    if (pos_ >= s_.size()) return std::nullopt;
    const char c = s_[pos_];
    if (c == '{') return parseObj();
    if (c == '[') return parseArr();
    if (c == '"') {
      auto str = parseStr();
      if (!str) return std::nullopt;
      return JsonVal{std::move(*str)};
    }
    if (c == 't' && s_.substr(pos_, 4u) == "true") {
      pos_ += 4u;
      return JsonVal{true};
    }
    if (c == 'f' && s_.substr(pos_, 5u) == "false") {
      pos_ += 5u;
      return JsonVal{false};
    }
    if (c == 'n' && s_.substr(pos_, 4u) == "null") {
      pos_ += 4u;
      return JsonVal{nullptr};
    }
    return parseNum();
  }

  std::optional<std::string> parseStr() {
    if (pos_ >= s_.size() || s_[pos_] != '"') return std::nullopt;
    ++pos_;
    std::string out;
    while (pos_ < s_.size()) {
      const char c = s_[pos_++];
      if (c == '"') return out;
      if (c == '\\') {
        if (pos_ >= s_.size()) return std::nullopt;
        const char e = s_[pos_++];
        switch (e) {
          case '"': out.push_back('"'); break;
          case '\\': out.push_back('\\'); break;
          case '/': out.push_back('/'); break;
          case 'n': out.push_back('\n'); break;
          case 'r': out.push_back('\r'); break;
          case 't': out.push_back('\t'); break;
          default: out.push_back(e); break;
        }
      } else {
        out.push_back(c);
      }
    }
    return std::nullopt;
  }

  std::optional<JsonVal> parseNum() {
    const std::size_t start = pos_;
    if (pos_ < s_.size() && s_[pos_] == '-') ++pos_;
    while (pos_ < s_.size() && ((s_[pos_] >= '0' && s_[pos_] <= '9') || s_[pos_] == '.' || s_[pos_] == 'e' ||
                                s_[pos_] == 'E' || s_[pos_] == '+' || s_[pos_] == '-')) {
      if ((s_[pos_] == '+' || s_[pos_] == '-') && pos_ > start && s_[pos_ - 1u] != 'e' && s_[pos_ - 1u] != 'E') break;
      ++pos_;
    }
    if (pos_ == start) return std::nullopt;
    try {
      const std::string tok(s_.substr(start, pos_ - start));
      std::size_t consumed = 0;
      const double v = std::stod(tok, &consumed);
      if (consumed != tok.size() || !std::isfinite(v)) return std::nullopt;
      return JsonVal{v};
    } catch (...) {
      return std::nullopt;
    }
  }

  std::optional<JsonVal> parseArr() {
    ++pos_;  // '['
    JsonVal::Arr arr;
    skipWs();
    if (pos_ < s_.size() && s_[pos_] == ']') {
      ++pos_;
      return JsonVal{std::move(arr)};
    }
    for (;;) {
      auto item = parseValue();
      if (!item) return std::nullopt;
      arr.push_back(std::move(*item));
      skipWs();
      if (pos_ >= s_.size()) return std::nullopt;
      if (s_[pos_] == ']') {
        ++pos_;
        return JsonVal{std::move(arr)};
      }
      if (s_[pos_] != ',') return std::nullopt;
      ++pos_;
    }
  }

  std::optional<JsonVal> parseObj() {
    ++pos_;  // '{'
    JsonVal::Obj obj;
    skipWs();
    if (pos_ < s_.size() && s_[pos_] == '}') {
      ++pos_;
      return JsonVal{std::move(obj)};
    }
    for (;;) {
      skipWs();
      auto key = parseStr();
      if (!key) return std::nullopt;
      skipWs();
      if (pos_ >= s_.size() || s_[pos_] != ':') return std::nullopt;
      ++pos_;
      auto val = parseValue();
      if (!val) return std::nullopt;
      obj[std::move(*key)] = std::move(*val);
      skipWs();
      if (pos_ >= s_.size()) return std::nullopt;
      if (s_[pos_] == '}') {
        ++pos_;
        return JsonVal{std::move(obj)};
      }
      if (s_[pos_] != ',') return std::nullopt;
      ++pos_;
    }
  }

  std::string_view s_;
  std::size_t pos_ = 0u;
};

struct ShapeCookJob {
  std::string lookupKey;
  as::AssetGuid sourceAsset{};
  bool isHeightField = false;
  std::uint8_t meshShapeMode = 0u;  // 0 = StaticTriangleMesh, 1 = ConvexHull
  float convexHullMaxError = 0.05f;
  float simplifyTargetRatio = 1.0f;
  std::array<float, 3> hfScale{10.0f, 5.0f, 10.0f};
  std::uint32_t hfSampleCount = 0u;
  std::uint32_t hfBlockSize = 2u;
};

std::string buildMeshLookupKey(const as::AssetGuid& guid, std::uint8_t mode, float maxErr, float simpRatio) {
  return "mesh:" + as::toString(guid) + ":mode=" + std::to_string(mode) + ":err=" + fmtF4(maxErr) +
         ":simp=" + fmtF4(simpRatio);
}

std::string buildHeightFieldLookupKey(const as::AssetGuid& guid, const std::array<float, 3>& scale,
                                      std::uint32_t sampleCount, std::uint32_t blockSize) {
  return "hf:" + as::toString(guid) + ":sx=" + fmtF4(scale[0]) + ":sy=" + fmtF4(scale[1]) +
         ":sz=" + fmtF4(scale[2]) + ":n=" + std::to_string(sampleCount) + ":b=" + std::to_string(blockSize);
}

// Bilinearly resamples normalized [0..1] grayscale grid of size (srcW x srcH) into (dstN x dstN).
void resampleHeightGrid(const std::vector<float>& src, int srcW, int srcH, std::uint32_t dstN,
                        std::vector<float>& dst) {
  dst.resize(static_cast<std::size_t>(dstN) * static_cast<std::size_t>(dstN));
  const auto sampleAt = [&](int x, int y) noexcept {
    x = std::clamp(x, 0, srcW - 1);
    y = std::clamp(y, 0, srcH - 1);
    return src[static_cast<std::size_t>(y) * static_cast<std::size_t>(srcW) + static_cast<std::size_t>(x)];
  };
  const float denom = dstN > 1u ? static_cast<float>(dstN - 1u) : 1.0f;
  for (std::uint32_t y = 0u; y < dstN; ++y) {
    const float v = (static_cast<float>(y) / denom) * static_cast<float>(srcH - 1);
    const int y0 = static_cast<int>(std::floor(v));
    const int y1 = std::min(y0 + 1, srcH - 1);
    const float fy = v - static_cast<float>(y0);
    for (std::uint32_t x = 0u; x < dstN; ++x) {
      const float u = (static_cast<float>(x) / denom) * static_cast<float>(srcW - 1);
      const int x0 = static_cast<int>(std::floor(u));
      const int x1 = std::min(x0 + 1, srcW - 1);
      const float fx = u - static_cast<float>(x0);
      const float h00 = sampleAt(x0, y0);
      const float h10 = sampleAt(x1, y0);
      const float h01 = sampleAt(x0, y1);
      const float h11 = sampleAt(x1, y1);
      const float top = h00 + (h10 - h00) * fx;
      const float bot = h01 + (h11 - h01) * fx;
      dst[static_cast<std::size_t>(y) * static_cast<std::size_t>(dstN) + static_cast<std::size_t>(x)] =
          top + (bot - top) * fy;
    }
  }
}

bool decodeHeightMapToNormalized(const fs::path& projectRoot,
                                 const as::AssetCatalogRecord& rec,
                                 std::vector<float>& outGrid,
                                 int& outW,
                                 int& outH,
                                 std::array<std::uint8_t, 32>& outContentSha,
                                 std::string& outError) {
  // Prefer uncompressed source PNG when projectRoot is provided so BC7/ASTC compression never perturbs heights.
  if (!projectRoot.empty()) {
    const fs::path rootDir = (rec.source.root == as::CatalogRoot::Content) ? (projectRoot / "content")
                                                                           : (projectRoot / "assets");
    const fs::path srcPath = rootDir / fs::path(rec.source.path);
    std::error_code ec;
    if (fs::is_regular_file(srcPath, ec)) {
      const auto rawBytes = readFileBytes(srcPath);
      if (!rawBytes) {
        outError = "cannot read heightmap source image: " + srcPath.generic_string();
        return false;
      }
      outContentSha = computeSha256(*rawBytes);
      int w = 0, h = 0, ch = 0;
      if (stbi_is_16_bit_from_memory(rawBytes->data(), static_cast<int>(rawBytes->size()))) {
        stbi_us* px = stbi_load_16_from_memory(rawBytes->data(), static_cast<int>(rawBytes->size()), &w, &h, &ch, 1);
        if (px == nullptr || w < 2 || h < 2) {
          if (px != nullptr) stbi_image_free(px);
          outError = "failed to decode 16-bit heightmap PNG: " + srcPath.generic_string();
          return false;
        }
        outW = w;
        outH = h;
        outGrid.resize(static_cast<std::size_t>(w) * static_cast<std::size_t>(h));
        for (std::size_t i = 0; i < outGrid.size(); ++i) outGrid[i] = static_cast<float>(px[i]) / 65535.0f;
        stbi_image_free(px);
        return true;
      }
      stbi_uc* px = stbi_load_from_memory(rawBytes->data(), static_cast<int>(rawBytes->size()), &w, &h, &ch, 1);
      if (px == nullptr || w < 2 || h < 2) {
        if (px != nullptr) stbi_image_free(px);
        outError = "failed to decode 8-bit heightmap PNG: " + srcPath.generic_string();
        return false;
      }
      outW = w;
      outH = h;
      outGrid.resize(static_cast<std::size_t>(w) * static_cast<std::size_t>(h));
      for (std::size_t i = 0; i < outGrid.size(); ++i) outGrid[i] = static_cast<float>(px[i]) / 255.0f;
      stbi_image_free(px);
      return true;
    }
  }

  // Fallback: load cooked RGBA8 .atex directly when uncompressed.
  const auto artBytes = readFileBytes(fs::path(rec.artifact));
  if (!artBytes) {
    outError = "cannot read cooked texture artifact: " + rec.artifact;
    return false;
  }
  outContentSha = computeSha256(*artBytes);
  auto loaded = as::loadTextureAsset(rec.artifact, rec.metadata);
  if (loaded.isErr()) {
    outError = "failed to load cooked heightmap texture: " + rec.artifact;
    return false;
  }
  const as::TextureAssetData& tex = loaded.value();
  if (tex.layout != as::TextureDataLayout::Rgba8 || tex.width < 2u || tex.height < 2u) {
    outError = "cooked heightmap texture is block-compressed; pass --project-root to decode uncompressed source PNG: " +
               rec.artifact;
    return false;
  }
  outW = static_cast<int>(tex.width);
  outH = static_cast<int>(tex.height);
  const std::size_t count = static_cast<std::size_t>(outW) * static_cast<std::size_t>(outH);
  outGrid.resize(count);
  const std::vector<std::uint8_t>& px = tex.pixelBytes;
  for (std::size_t i = 0; i < count; ++i) {
    outGrid[i] = static_cast<float>(px[i * 4u]) / 255.0f;
  }
  return true;
}

}  // namespace

int runCookPhysicsMode(const CookCommandRequest& request) {
#if !ATLANTIS_COOKER_HAS_PHYSICS
  std::cerr << "atlantis_asset_cooker: cook-physics requested but ATLANTIS_ENABLE_PHYSICS_JOLT=OFF\n";
  return 1;
#else
  std::error_code ec;
  const fs::path manifestIn(request.componentsManifestPath);
  const fs::path stageRoot(request.stageRoot);
  const fs::path outDir(request.outputDir);
  const fs::path manifestOut(request.manifestOutPath);
  const fs::path projectRoot(request.projectRoot);

  // Collect unique MeshCollider3D / HeightFieldCollider3D cook jobs across all scenes in scene_components_manifest.json.
  std::map<std::string, ShapeCookJob> jobs;
  if (fs::is_regular_file(manifestIn, ec)) {
    const auto bytes = readFileBytes(manifestIn);
    if (!bytes) {
      std::cerr << "atlantis_asset_cooker: cook-physics cannot read " << manifestIn.generic_string() << "\n";
      return 1;
    }
    const std::string text(reinterpret_cast<const char*>(bytes->data()), bytes->size());
    JsonParser parser(text);
    const auto rootOpt = parser.parse();
    if (!rootOpt || !rootOpt->find("scenes") || !rootOpt->find("scenes")->asArr()) {
      std::cerr << "atlantis_asset_cooker: cook-physics malformed scene_components_manifest.json\n";
      return 1;
    }

    for (const JsonVal& sceneEl : *rootOpt->find("scenes")->asArr()) {
      const JsonVal* cpEl = sceneEl.find("componentsPath");
      if (cpEl == nullptr || cpEl->asStr() == nullptr || cpEl->asStr()->empty()) continue;
      const fs::path sidecarPath = stageRoot / fs::path(*cpEl->asStr());
      const auto scBytes = readFileBytes(sidecarPath);
      if (!scBytes) {
        std::cerr << "atlantis_asset_cooker: cook-physics missing staged sidecar: " << sidecarPath.generic_string()
                  << "\n";
        return 1;
      }
      const std::string scText(reinterpret_cast<const char*>(scBytes->data()), scBytes->size());
      JsonParser scParser(scText);
      const auto scRoot = scParser.parse();
      if (!scRoot || !scRoot->find("entities") || !scRoot->find("entities")->asArr()) {
        std::cerr << "atlantis_asset_cooker: cook-physics malformed sidecar: " << sidecarPath.generic_string() << "\n";
        return 1;
      }

      for (const JsonVal& entEl : *scRoot->find("entities")->asArr()) {
        const JsonVal* compsEl = entEl.find("components");
        if (compsEl == nullptr || compsEl->asArr() == nullptr) continue;
        for (const JsonVal& compEl : *compsEl->asArr()) {
          const JsonVal* typeEl = compEl.find("type");
          const JsonVal* fieldsEl = compEl.find("fields");
          if (typeEl == nullptr || typeEl->asStr() == nullptr || fieldsEl == nullptr) continue;
          const std::string& typeName = *typeEl->asStr();

          if (typeName == "Atlantis.Engine.MeshCollider3D") {
            const JsonVal* assetEl = fieldsEl->find("SourceMeshAsset");
            if (assetEl == nullptr || assetEl->asStr() == nullptr) continue;
            if (*assetEl->asStr() == "00000000-0000-0000-0000-000000000000") continue;
            const auto guidRes = as::parseAssetGuid(*assetEl->asStr());
            if (guidRes.isErr()) {
              std::cerr << "atlantis_asset_cooker: invalid MeshCollider3D.SourceMeshAsset GUID: "
                        << *assetEl->asStr() << "\n";
              return 1;
            }
            const std::uint8_t mode =
                fieldsEl->find("ShapeMode") && fieldsEl->find("ShapeMode")->asNum()
                    ? static_cast<std::uint8_t>(*fieldsEl->find("ShapeMode")->asNum())
                    : 0u;
            const float maxErr =
                fieldsEl->find("ConvexHullMaxError") && fieldsEl->find("ConvexHullMaxError")->asNum()
                    ? static_cast<float>(*fieldsEl->find("ConvexHullMaxError")->asNum())
                    : 0.05f;
            const float simpRatio =
                fieldsEl->find("SimplifyTargetRatio") && fieldsEl->find("SimplifyTargetRatio")->asNum()
                    ? static_cast<float>(*fieldsEl->find("SimplifyTargetRatio")->asNum())
                    : 1.0f;
            const std::string key = buildMeshLookupKey(guidRes.value(), mode, maxErr, simpRatio);
            jobs[key] = ShapeCookJob{key, guidRes.value(), false, mode, maxErr, simpRatio, {}, 0u, 2u};
          } else if (typeName == "Atlantis.Engine.HeightFieldCollider3D") {
            const JsonVal* assetEl = fieldsEl->find("HeightMapAsset");
            if (assetEl == nullptr || assetEl->asStr() == nullptr) continue;
            if (*assetEl->asStr() == "00000000-0000-0000-0000-000000000000") continue;
            const auto guidRes = as::parseAssetGuid(*assetEl->asStr());
            if (guidRes.isErr()) {
              std::cerr << "atlantis_asset_cooker: invalid HeightFieldCollider3D.HeightMapAsset GUID: "
                        << *assetEl->asStr() << "\n";
              return 1;
            }
            std::array<float, 3> scale{10.0f, 5.0f, 10.0f};
            if (const JsonVal* scEl = fieldsEl->find("Scale"); scEl != nullptr && scEl->asArr() != nullptr &&
                scEl->asArr()->size() == 3u) {
              for (int k = 0; k < 3; ++k) {
                if (auto n = (*scEl->asArr())[static_cast<std::size_t>(k)].asNum()) scale[k] = static_cast<float>(*n);
              }
            }
            const std::uint32_t sampleCount =
                fieldsEl->find("SampleCount") && fieldsEl->find("SampleCount")->asNum()
                    ? static_cast<std::uint32_t>(*fieldsEl->find("SampleCount")->asNum())
                    : 0u;
            const std::uint32_t blockSize =
                fieldsEl->find("BlockSize") && fieldsEl->find("BlockSize")->asNum()
                    ? static_cast<std::uint32_t>(*fieldsEl->find("BlockSize")->asNum())
                    : 2u;
            const std::string key = buildHeightFieldLookupKey(guidRes.value(), scale, sampleCount, blockSize);
            jobs[key] = ShapeCookJob{key, guidRes.value(), true, 0u, 0.0f, 1.0f, scale, sampleCount, blockSize};
          }
        }
      }
    }
  }

  const std::uint64_t fp = atlantis::physics::physicsShapeCacheFingerprint();
  const std::string fpHex = u64Hex(fp);

  struct ManifestEntry {
    std::string key;
    std::string sourceAsset;
    std::string shapeKind;
    std::string blobRelPath;
    std::string sourceSha256;
    std::string configSha256;
    bool isDynamicCompatible = false;
  };
  std::vector<ManifestEntry> manifestEntries;
  std::set<std::string> keepFiles;
  std::size_t cookedCount = 0u;
  std::size_t cachedCount = 0u;

  if (!jobs.empty()) {
    auto catalogRes = as::loadAssetCatalog(request.catalogPath);
    if (catalogRes.isErr()) {
      std::cerr << "atlantis_asset_cooker: cook-physics cannot load asset catalog: " << request.catalogPath << "\n";
      return 1;
    }
    const as::AssetCatalog& catalog = catalogRes.value();
    fs::create_directories(outDir, ec);

    for (const auto& [key, job] : jobs) {
      const as::AssetCatalogRecord* rec = catalog.find(job.sourceAsset);
      if (rec == nullptr) {
        std::cerr << "atlantis_asset_cooker: cook-physics missing catalog asset " << as::toString(job.sourceAsset)
                  << " referenced by " << key << "\n";
        return 1;
      }

      const std::array<std::uint8_t, 32> cfgSha = computeSha256(
          std::span<const std::uint8_t>(reinterpret_cast<const std::uint8_t*>(key.data()), key.size()));
      std::array<std::uint8_t, 32> srcSha{};
      atlantis::physics::ShapeKind targetKind = atlantis::physics::ShapeKind::TriangleMesh;
      std::string kindName;
      std::vector<float> heightGridRaw;
      int hfSrcW = 0, hfSrcH = 0;

      if (!job.isHeightField) {
        if (rec->type != as::CatalogAssetType::Mesh) {
          std::cerr << "atlantis_asset_cooker: MeshCollider3D.SourceMeshAsset " << as::toString(job.sourceAsset)
                    << " is not a Mesh asset\n";
          return 1;
        }
        if (job.meshShapeMode > 1u) {
          std::cerr << "atlantis_asset_cooker: unsupported MeshCollider3D.ShapeMode="
                    << static_cast<int>(job.meshShapeMode) << "\n";
          return 1;
        }
        const auto artBytes = readFileBytes(fs::path(rec->artifact));
        if (!artBytes) {
          std::cerr << "atlantis_asset_cooker: cannot read cooked mesh artifact: " << rec->artifact << "\n";
          return 1;
        }
        srcSha = computeSha256(*artBytes);
        targetKind = (job.meshShapeMode == 1u) ? atlantis::physics::ShapeKind::ConvexHull
                                               : atlantis::physics::ShapeKind::TriangleMesh;
        kindName = (job.meshShapeMode == 1u) ? "ConvexHull" : "TriangleMesh";
      } else {
        if (rec->type != as::CatalogAssetType::Texture) {
          std::cerr << "atlantis_asset_cooker: HeightFieldCollider3D.HeightMapAsset " << as::toString(job.sourceAsset)
                    << " is not a Texture asset\n";
          return 1;
        }
        std::string decodeErr;
        if (!decodeHeightMapToNormalized(projectRoot, *rec, heightGridRaw, hfSrcW, hfSrcH, srcSha, decodeErr)) {
          std::cerr << "atlantis_asset_cooker: " << decodeErr << "\n";
          return 1;
        }
        targetKind = atlantis::physics::ShapeKind::HeightField;
        kindName = "HeightField";
      }

      const std::string srcHex = toHex(srcSha);
      const std::string cfgHex = toHex(cfgSha);
      const std::string fileName = fpHex + "_" + srcHex.substr(0, 16) + "_" + cfgHex.substr(0, 16) + ".aphysshape";
      const fs::path blobPath = outDir / fileName;
      keepFiles.insert(fileName);

      // Check derived cache validity (fingerprint, shapeKind, sourceSha, configSha, payload integrity).
      bool reused = false;
      bool dynCompat = (targetKind == atlantis::physics::ShapeKind::ConvexHull);
      if (!request.forceRecook && fs::is_regular_file(blobPath, ec)) {
        if (const auto existing = readFileBytes(blobPath)) {
          auto info = atlantis::physics::inspectShapeBlob(*existing);
          if (info.isOk() && info.value().shapeKind == targetKind && info.value().sourceContentSha256 == srcSha &&
              info.value().configSha256 == cfgSha) {
            reused = true;
            dynCompat = info.value().isDynamicCompatible;
            ++cachedCount;
          }
        }
      }

      if (!reused) {
        atlantis::physics::ShapeCookDesc cook{};
        cook.kind = targetKind;
        cook.sourceContentSha256 = srcSha;
        cook.configSha256 = cfgSha;
        std::vector<float> vertsXyz;
        std::vector<std::uint32_t> indices;
        std::vector<float> resampledHeights;

        if (!job.isHeightField) {
          auto meshRes = as::loadStaticMeshAsset(rec->artifact, rec->metadata);
          if (meshRes.isErr()) {
            std::cerr << "atlantis_asset_cooker: failed to decode static mesh: " << rec->artifact << "\n";
            return 1;
          }
          const as::StaticMeshAssetData& mesh = meshRes.value();
          const std::uint32_t vCount = mesh.vertexCount();
          const std::uint32_t stride = mesh.vertexStrideBytes();
          const auto& vBytes = mesh.vertexBytes();
          vertsXyz.resize(static_cast<std::size_t>(vCount) * 3u);
          for (std::uint32_t i = 0u; i < vCount; ++i) {
            const std::size_t base = static_cast<std::size_t>(i) * stride + as::kMeshArtifactPositionOffsetBytes;
            std::memcpy(&vertsXyz[static_cast<std::size_t>(i) * 3u], vBytes.data() + base, sizeof(float) * 3u);
          }
          if (mesh.indexType() == as::MeshIndexType::Uint32) {
            indices = mesh.indices32();
          } else {
            const auto& i16 = mesh.indices();
            indices.resize(i16.size());
            for (std::size_t i = 0; i < i16.size(); ++i) indices[i] = i16[i];
          }
          cook.verticesXyz = vertsXyz;
          cook.indices = indices;
          cook.convexHullMaxError = job.convexHullMaxError;
          cook.simplifyTargetRatio = job.simplifyTargetRatio;
        } else {
          const std::uint32_t blockSize = std::clamp<std::uint32_t>(job.hfBlockSize, 2u, 8u);
          std::uint32_t sampleCount = job.hfSampleCount;
          if (sampleCount == 0u) {
            sampleCount = static_cast<std::uint32_t>(std::min(hfSrcW, hfSrcH));
            sampleCount = (sampleCount / blockSize) * blockSize;
            if (sampleCount < blockSize * 2u) sampleCount = blockSize * 2u;
          }
          resampleHeightGrid(heightGridRaw, hfSrcW, hfSrcH, sampleCount, resampledHeights);
          const float denom = sampleCount > 1u ? static_cast<float>(sampleCount - 1u) : 1.0f;
          cook.heightSamples = resampledHeights;
          cook.heightSampleCount = sampleCount;
          cook.heightBlockSize = blockSize;
          cook.heightOffset = {-0.5f * job.hfScale[0], 0.0f, -0.5f * job.hfScale[2]};
          cook.heightScale = {job.hfScale[0] / denom, job.hfScale[1], job.hfScale[2] / denom};
        }

        auto blobRes = atlantis::physics::cookShapeToBlob(cook);
        if (blobRes.isErr()) {
          std::cerr << "atlantis_asset_cooker: cookShapeToBlob failed for " << key << ": " << blobRes.error().message
                    << "\n";
          return 1;
        }
        auto infoRes = atlantis::physics::inspectShapeBlob(blobRes.value());
        if (infoRes.isErr()) {
          std::cerr << "atlantis_asset_cooker: freshly cooked shape failed validation: " << infoRes.error().message
                    << "\n";
          return 1;
        }
        dynCompat = infoRes.value().isDynamicCompatible;
        if (!writeFileAtomic(blobPath, blobRes.value())) {
          std::cerr << "atlantis_asset_cooker: failed to write " << blobPath.generic_string() << "\n";
          return 1;
        }
        ++cookedCount;
      }

      const fs::path relToManifest = fs::relative(blobPath, manifestOut.parent_path(), ec);
      const std::string relStr = ec ? ("physics_shapes/" + fileName) : relToManifest.generic_string();
      manifestEntries.push_back(
          ManifestEntry{key, as::toString(job.sourceAsset), kindName, relStr, srcHex, cfgHex, dynCompat});
    }
  }

  // Prune stale .aphysshape files no longer referenced by any scene collider.
  if (fs::is_directory(outDir, ec)) {
    for (const auto& entry : fs::directory_iterator(outDir, ec)) {
      if (!entry.is_regular_file(ec)) continue;
      const std::string fn = entry.path().filename().generic_string();
      if (fn.ends_with(".aphysshape") && !keepFiles.contains(fn)) {
        fs::remove(entry.path(), ec);
      }
    }
  }

  // Write canonical cooked/physics_shapes_manifest.json atomically.
  std::ostringstream json;
  json << "{\n"
       << "  \"schema\": \"atlantis.physics_shapes_manifest/1\",\n"
       << "  \"joltFingerprint\": \"" << fpHex << "\",\n"
       << "  \"entries\": [";
  if (!manifestEntries.empty()) json << "\n";
  for (std::size_t i = 0; i < manifestEntries.size(); ++i) {
    const ManifestEntry& e = manifestEntries[i];
    json << "    {\n"
         << "      \"key\": \"" << e.key << "\",\n"
         << "      \"sourceAsset\": \"" << e.sourceAsset << "\",\n"
         << "      \"shapeKind\": \"" << e.shapeKind << "\",\n"
         << "      \"blobPath\": \"" << e.blobRelPath << "\",\n"
         << "      \"sourceSha256\": \"" << e.sourceSha256 << "\",\n"
         << "      \"configSha256\": \"" << e.configSha256 << "\",\n"
         << "      \"isDynamicCompatible\": " << (e.isDynamicCompatible ? "true" : "false") << "\n"
         << (i + 1 < manifestEntries.size() ? "    },\n" : "    }\n");
  }
  json << (manifestEntries.empty() ? "]\n" : "  ]\n") << "}\n";
  const std::string manifestStr = json.str();
  if (!writeFileAtomic(manifestOut, std::span<const std::uint8_t>(
                                        reinterpret_cast<const std::uint8_t*>(manifestStr.data()),
                                        manifestStr.size()))) {
    std::cerr << "atlantis_asset_cooker: failed to write " << manifestOut.generic_string() << "\n";
    return 1;
  }

  std::cout << "atlantis_asset_cooker: cook-physics: " << manifestEntries.size() << " shape(s) (" << cookedCount
            << " cooked, " << cachedCount << " cached) -> " << manifestOut.generic_string() << "\n";
  return 0;
#endif
}

}  // namespace atlantis::tools::asset_cooker
