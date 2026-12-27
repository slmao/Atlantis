#include <atlantis/asset_system/cook_texture.h>

#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/asset_system/texture_metadata.h>

#include <catch2/catch_test_macros.hpp>

#include <atomic>
#include <filesystem>
#include <fstream>
#include <random>
#include <sstream>
#include <string>

#include <atlantis/asset_system/asset_guid.h>
#include <string_view>

namespace {

// Plan 0047 M3: a deterministic, non-nil test identity per logical path, so
// a test's cross-references (scene -> mesh, material -> texture) agree.
[[nodiscard]] atlantis::asset_system::AssetGuid testAssetGuid(std::string_view key) {
  return atlantis::asset_system::deriveAssetGuid(
      atlantis::asset_system::parseAssetGuid("00470047-0047-4047-8047-004700470047").value(), key);
}

}  // namespace
using namespace atlantis::asset_system;

namespace {

namespace fs = std::filesystem;

// Per-process tag: catch_discover_tests runs each TEST_CASE in its own
// process under ctest -j, and the counter below restarts at 0 in each.
const std::string gProcessTag = std::to_string(std::random_device{}());
std::atomic<int> gScratchCounter{0};

struct TempDirGuard {
  fs::path path;
  explicit TempDirGuard(const std::string& label)
      : path(fs::temp_directory_path() / "atlantis_asset_system_cook_texture_tests" /
              (label + "_" + gProcessTag + "_" + std::to_string(gScratchCounter.fetch_add(1)))) {
    fs::create_directories(path);
  }
  ~TempDirGuard() {
    std::error_code ec;
    fs::remove_all(path, ec);
  }
  TempDirGuard(const TempDirGuard&) = delete;
  TempDirGuard& operator=(const TempDirGuard&) = delete;
};

[[nodiscard]] std::vector<std::uint8_t> makeRgbaBytes(std::uint32_t width, std::uint32_t height) {
  std::vector<std::uint8_t> bytes(static_cast<std::size_t>(width) * height * 4);
  for (std::size_t i = 0; i < bytes.size(); ++i) bytes[i] = static_cast<std::uint8_t>((i * 7 + 3) % 256);
  return bytes;
}

[[nodiscard]] std::string readFile(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  std::ostringstream buffer;
  buffer << in.rdbuf();
  return buffer.str();
}

}  // namespace

TEST_CASE("cookTexture writes a well-formed artifact/metadata pair", "[asset_system]") {
  TempDirGuard dir("success");
  const auto pixels = makeRgbaBytes(4, 4);
  const fs::path artifactPath = dir.path / "checker.atex";
  const fs::path metadataPath = dir.path / "checker.atex.meta.txt";

  const auto result = cookTexture(pixels.data(), 4, 4, 3, TextureColorSpace::Srgb, "textures/checker.png",
                                   testAssetGuid("textures/checker.png"),
                                   artifactPath, metadataPath);
  REQUIRE(result.isOk());
  REQUIRE(fs::exists(artifactPath));
  REQUIRE(fs::exists(metadataPath));

  const std::string artifactText = readFile(artifactPath);
  std::vector<std::byte> artifactBytes(artifactText.size());
  for (std::size_t i = 0; i < artifactText.size(); ++i) {
    artifactBytes[i] = static_cast<std::byte>(static_cast<unsigned char>(artifactText[i]));
  }
  const auto decoded = decodeTextureArtifact(artifactBytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().width == 4);
  CHECK(decoded.value().height == 4);
  CHECK(decoded.value().colorSpace == TextureColorSpace::Srgb);
  CHECK(decoded.value().pixelBytes == pixels);

  const auto metadata = parseTextureMetadata(readFile(metadataPath));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().sourceLogicalPath == "textures/checker.png");
  CHECK(metadata.value().width == 4);
  CHECK(metadata.value().height == 4);
  CHECK(metadata.value().format == TextureColorSpace::Srgb);
  CHECK(metadata.value().channelsInFile == 3);
  CHECK(metadata.value().assetId == assetKey(testAssetGuid("textures/checker.png")));
}

TEST_CASE("cookTexture rejects a zero width or height", "[asset_system]") {
  const auto pixels = makeRgbaBytes(1, 1);
  TempDirGuard dir("zero_dimension");

  SECTION("zero width") {
    const auto result = cookTexture(pixels.data(), 0, 1, 4, TextureColorSpace::Unorm, "a.png",
                                     testAssetGuid("a.png"),
                                     dir.path / "a.atex", dir.path / "a.atex.meta.txt");
    REQUIRE(result.isErr());
    CHECK(result.error() == TextureCookError::ZeroDimension);
  }

  SECTION("zero height") {
    const auto result = cookTexture(pixels.data(), 1, 0, 4, TextureColorSpace::Unorm, "a.png",
                                     testAssetGuid("a.png"),
                                     dir.path / "a.atex", dir.path / "a.atex.meta.txt");
    REQUIRE(result.isErr());
    CHECK(result.error() == TextureCookError::ZeroDimension);
  }
}

TEST_CASE("cookTexture rejects a dimension exceeding kMaxTextureDimension", "[asset_system]") {
  TempDirGuard dir("dimension_exceeds_maximum");
  const auto pixels = makeRgbaBytes(1, 1);
  const auto result = cookTexture(pixels.data(), kMaxTextureDimension + 1, 1, 4, TextureColorSpace::Unorm, "a.png",
                                   testAssetGuid("a.png"),
                                   dir.path / "a.atex", dir.path / "a.atex.meta.txt");
  REQUIRE(result.isErr());
  CHECK(result.error() == TextureCookError::DimensionExceedsMaximum);
}

TEST_CASE("cookTexture reports AtomicWriteFailed when the artifact output path is a directory", "[asset_system]") {
  TempDirGuard dir("atomic_write_failed");
  const auto pixels = makeRgbaBytes(1, 1);
  const fs::path artifactPath = dir.path / "a.atex";
  fs::create_directories(artifactPath);

  const auto result = cookTexture(pixels.data(), 1, 1, 4, TextureColorSpace::Unorm, "a.png", testAssetGuid("a.png"), artifactPath,
                                   dir.path / "a.atex.meta.txt");
  REQUIRE(result.isErr());
  CHECK(result.error() == TextureCookError::AtomicWriteFailed);
}

TEST_CASE("cookTexture is deterministic -- cooking the same decoded bytes twice produces identical artifact bytes",
          "[asset_system]") {
  TempDirGuard dir("determinism");
  const auto pixels = makeRgbaBytes(8, 8);

  const auto firstResult = cookTexture(pixels.data(), 8, 8, 4, TextureColorSpace::Unorm, "a.png",
                                        testAssetGuid("a.png"),
                                        dir.path / "first.atex", dir.path / "first.atex.meta.txt");
  REQUIRE(firstResult.isOk());
  const auto secondResult = cookTexture(pixels.data(), 8, 8, 4, TextureColorSpace::Unorm, "a.png",
                                         testAssetGuid("a.png"),
                                         dir.path / "second.atex", dir.path / "second.atex.meta.txt");
  REQUIRE(secondResult.isOk());

  CHECK(readFile(dir.path / "first.atex") == readFile(dir.path / "second.atex"));
  CHECK(readFile(dir.path / "first.atex.meta.txt") == readFile(dir.path / "second.atex.meta.txt"));
}

// Plan 0016's own "Human Review Correction -- 2026-08-24" (Verification
// V47): cookTexture() now normalizes logicalPathInput via the same
// normalizeLogicalPath() cookStaticMesh() already calls, so every
// malformed form logical_path_tests.cpp already proves normalizeLogicalPath()
// itself rejects must be rejected here too, via the new
// TextureCookError::LogicalPathInvalid -- not silently accepted the way
// the pre-correction cookTexture() (which never normalized its input at
// all) would have.
TEST_CASE("cookTexture rejects every malformed logical path normalizeLogicalPath() itself rejects",
          "[asset_system]") {
  TempDirGuard dir("logical_path_invalid");
  const auto pixels = makeRgbaBytes(1, 1);

  const auto reject = [&](const std::string& malformedPath) {
    const auto result = cookTexture(pixels.data(), 1, 1, 4, TextureColorSpace::Unorm, malformedPath,
                                     testAssetGuid(malformedPath),
                                     dir.path / "a.atex", dir.path / "a.atex.meta.txt");
    REQUIRE(result.isErr());
    CHECK(result.error() == TextureCookError::LogicalPathInvalid);
    CHECK_FALSE(fs::exists(dir.path / "a.atex"));
  };

  SECTION("empty path") { reject(""); }
  SECTION("path that normalizes to nothing") { reject("."); }
  SECTION("absolute POSIX-style path") { reject("/textures/a.png"); }
  SECTION("UNC-style path") { reject("\\\\server\\share\\textures\\a.png"); }
  SECTION("Windows drive-letter prefix") { reject("C:\\textures\\a.png"); }
  SECTION("'..' escaping the asset root") { reject("../a.png"); }
  SECTION("non-ASCII byte") { reject("textures/caf\xC3\xA9.png"); }
  SECTION("disallowed colon not in drive-letter position") { reject("textures/foo:bar.png"); }
}

TEST_CASE("cookTexture accepts a not-yet-normalized logical path, cooking under its normalized form",
          "[asset_system]") {
  // Mirrors cookStaticMesh()'s own established shape: normalization
  // happens inside cookTexture() itself, so a caller-supplied path that
  // merely needs backslash/redundant-separator cleanup still succeeds,
  // and the recorded sourceLogicalPath reflects the normalized form, never
  // the raw caller input. The AssetId is the key of the GUID the caller
  // passed (Plan 0047 P7), independent of the path.
  TempDirGuard dir("logical_path_normalized");
  const auto pixels = makeRgbaBytes(1, 1);

  const auto result = cookTexture(pixels.data(), 1, 1, 4, TextureColorSpace::Unorm, "textures\\a.png",
                                   testAssetGuid("textures\\a.png"),
                                   dir.path / "a.atex", dir.path / "a.atex.meta.txt");
  REQUIRE(result.isOk());

  const auto metadata = parseTextureMetadata(readFile(dir.path / "a.atex.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().sourceLogicalPath == "textures/a.png");
  CHECK(metadata.value().assetId == assetKey(testAssetGuid("textures\\a.png")));
}

// ---------------------------------------------------------------------------
// Spec 0038 / Plan 0038 Milestone 2: cookTextureBc7() -- the verbatim
// block-bytes entry point. Validation cases here mirror cookTexture()'s
// own above (same writer, same error discipline), plus the two
// BC7-specific rejections the Spec's Requirement 5 names.
// ---------------------------------------------------------------------------

TEST_CASE("cookTextureBc7 writes a well-formed v3 artifact/metadata pair", "[asset_system]") {
  TempDirGuard dir("bc7_success");
  std::vector<std::uint8_t> blocks(static_cast<std::size_t>(bc7BlockByteCount(8, 8)));
  for (std::size_t i = 0; i < blocks.size(); ++i) blocks[i] = static_cast<std::uint8_t>((i * 11 + 5) % 256);

  const auto result = cookTextureBc7(blocks.data(), blocks.size(), 8, 8, 1, TextureColorSpace::Srgb,
                                     "textures/rust.dds", testAssetGuid("textures/rust.dds"), dir.path / "rust.atex", dir.path / "rust.atex.meta.txt");
  REQUIRE(result.isOk());

  const std::string artifactText = readFile(dir.path / "rust.atex");
  std::vector<std::byte> artifactBytes(artifactText.size());
  for (std::size_t i = 0; i < artifactText.size(); ++i) {
    artifactBytes[i] = static_cast<std::byte>(static_cast<unsigned char>(artifactText[i]));
  }
  const auto decoded = decodeTextureArtifact(artifactBytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().width == 8);
  CHECK(decoded.value().height == 8);
  CHECK(decoded.value().colorSpace == TextureColorSpace::Srgb);
  CHECK(decoded.value().layout == TextureDataLayout::Bc7);
  CHECK(decoded.value().pixelBytes == blocks);  // verbatim, never decoded

  const auto metadata = parseTextureMetadata(readFile(dir.path / "rust.atex.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().layout == TextureDataLayout::Bc7);
  CHECK(metadata.value().channelsInFile == 4);  // BC7 is always RGBA
  CHECK(metadata.value().assetId == assetKey(testAssetGuid("textures/rust.dds")));
  CHECK(metadata.value().mipCount == 1);
  CHECK(decoded.value().mipCount == 1);
}

TEST_CASE("cookTextureBc7 rejects non-4-aligned dimensions", "[asset_system]") {
  TempDirGuard dir("bc7_non_aligned");
  std::vector<std::uint8_t> blocks(16);

  SECTION("width not a multiple of 4") {
    const auto result = cookTextureBc7(blocks.data(), blocks.size(), 6, 4, 1, TextureColorSpace::Unorm, "a.dds",
                                       testAssetGuid("a.dds"),
                                       dir.path / "a.atex", dir.path / "a.atex.meta.txt");
    REQUIRE(result.isErr());
    CHECK(result.error() == TextureCookError::NonAlignedDimensions);
  }

  SECTION("height not a multiple of 4") {
    const auto result = cookTextureBc7(blocks.data(), blocks.size(), 4, 5, 1, TextureColorSpace::Unorm, "a.dds",
                                       testAssetGuid("a.dds"),
                                       dir.path / "a.atex", dir.path / "a.atex.meta.txt");
    REQUIRE(result.isErr());
    CHECK(result.error() == TextureCookError::NonAlignedDimensions);
  }
}

TEST_CASE("cookTextureBc7 rejects a block byte count that does not match the dimensions", "[asset_system]") {
  TempDirGuard dir("bc7_size_mismatch");
  std::vector<std::uint8_t> blocks(32);  // 8x8 needs 64, not 32

  const auto result = cookTextureBc7(blocks.data(), blocks.size(), 8, 8, 1, TextureColorSpace::Unorm, "a.dds",
                                     testAssetGuid("a.dds"),
                                     dir.path / "a.atex", dir.path / "a.atex.meta.txt");
  REQUIRE(result.isErr());
  CHECK(result.error() == TextureCookError::BlockDataSizeMismatch);
  CHECK_FALSE(fs::exists(dir.path / "a.atex"));
}

TEST_CASE("cookTextureBc7 rejects a malformed logical path like cookTexture does", "[asset_system]") {
  TempDirGuard dir("bc7_logical_path");
  std::vector<std::uint8_t> blocks(16);

  const auto result = cookTextureBc7(blocks.data(), blocks.size(), 4, 4, 1, TextureColorSpace::Unorm,
                                     "../escape.dds", testAssetGuid("../escape.dds"), dir.path / "a.atex", dir.path / "a.atex.meta.txt");
  REQUIRE(result.isErr());
  CHECK(result.error() == TextureCookError::LogicalPathInvalid);
}

// Spec 0045: cookTextureBc7() takes a whole mip chain.
TEST_CASE("cookTextureBc7 writes a full mip chain verbatim, with its count in artifact and metadata",
          "[asset_system][mip]") {
  TempDirGuard dir("bc7_chain");
  // 16x8: levels 16x8, 8x4, 4x2, 2x1, 1x1 -> 128 + 32 + 16 + 16 + 16 bytes.
  std::vector<std::uint8_t> chain(static_cast<std::size_t>(textureMipChainByteCount(16, 8, TextureDataLayout::Bc7, 5)));
  REQUIRE(chain.size() == 208);
  for (std::size_t i = 0; i < chain.size(); ++i) chain[i] = static_cast<std::uint8_t>((i * 5 + 1) % 256);

  const auto result = cookTextureBc7(chain.data(), chain.size(), 16, 8, 5, TextureColorSpace::Unorm, "t/chain.dds",
                                     testAssetGuid("t/chain.dds"),
                                     dir.path / "chain.atex", dir.path / "chain.atex.meta.txt");
  REQUIRE(result.isOk());
  const std::string artifactText = readFile(dir.path / "chain.atex");
  std::vector<std::byte> artifactBytes(artifactText.size());
  for (std::size_t i = 0; i < artifactText.size(); ++i) {
    artifactBytes[i] = static_cast<std::byte>(static_cast<unsigned char>(artifactText[i]));
  }
  const auto decoded = decodeTextureArtifact(artifactBytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().mipCount == 5);
  CHECK(decoded.value().pixelBytes == chain);
  const auto metadata = parseTextureMetadata(readFile(dir.path / "chain.atex.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().mipCount == 5);
}

TEST_CASE("cookTextureBc7 rejects a mip count of 0 or beyond the full chain, and a chain of the wrong size",
          "[asset_system][mip]") {
  TempDirGuard dir("bc7_chain_reject");
  std::vector<std::uint8_t> chain(static_cast<std::size_t>(textureMipChainByteCount(8, 8, TextureDataLayout::Bc7, 4)));
  for (const std::uint32_t count : {0U, 5U}) {  // an 8x8 texture has 4 levels
    const auto result = cookTextureBc7(chain.data(), chain.size(), 8, 8, count, TextureColorSpace::Unorm, "a.dds",
                                       testAssetGuid("a.dds"),
                                       dir.path / "a.atex", dir.path / "a.atex.meta.txt");
    REQUIRE(result.isErr());
    CHECK(result.error() == TextureCookError::InvalidMipCount);
  }
  // A 4-level payload declared as 3 levels.
  const auto result = cookTextureBc7(chain.data(), chain.size(), 8, 8, 3, TextureColorSpace::Unorm, "a.dds",
                                     testAssetGuid("a.dds"),
                                     dir.path / "a.atex", dir.path / "a.atex.meta.txt");
  REQUIRE(result.isErr());
  CHECK(result.error() == TextureCookError::BlockDataSizeMismatch);
  CHECK_FALSE(fs::exists(dir.path / "a.atex"));
}

TEST_CASE("33 cube look LUT packs red-fastest source data into validated linear half-float slices",
          "[asset_system][look_lut]") {
  TempDirGuard dir("look_lut");
  const auto artifact = dir.path / "look.atex";
  const auto meta = dir.path / "look.atex.meta.txt";
  const auto cook = [&](std::string_view text) {
    return cookLookLut(text, "tests/look.cube", testAssetGuid("tests/look.cube"), artifact, meta);
  };
  std::ostringstream rows;
  for (unsigned b = 0; b < 33; ++b)
    for (unsigned g = 0; g < 33; ++g)
      for (unsigned r = 0; r < 33; ++r)
        rows << r / 32.0f << ' ' << g / 32.0f << ' ' << b / 32.0f << '\n';
  const std::string payload = rows.str();
  const std::string header = "TITLE \"Axis markers\"\nDOMAIN_MIN 0 0 0\nDOMAIN_MAX 1 1 1\nLUT_3D_SIZE 33\n";
  REQUIRE(cook(header + payload).isOk());
  const auto metadata = parseTextureMetadata(readFile(meta));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().layout == TextureDataLayout::LookLutRgba16Float);
  const auto bytes = readFile(artifact);
  const auto raw = std::as_bytes(std::span(bytes));
  const auto decoded = decodeTextureArtifact(std::vector<std::byte>(raw.begin(), raw.end()));
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().width == 1089);
  CHECK(decoded.value().height == 33);
  CHECK(decoded.value().mipCount == 1);
  CHECK(decoded.value().colorSpace == TextureColorSpace::Unorm);
  const auto half = [&](unsigned r, unsigned g, unsigned b, unsigned channel) {
    const auto offset = 8u * (1089u * g + 33u * b + r) + 2u * channel;
    return decoded.value().pixelBytes[offset] | (decoded.value().pixelBytes[offset + 1] << 8);
  };
  CHECK(half(32, 0, 0, 0) == 0x3c00);
  CHECK(half(32, 0, 0, 1) == 0x0000);
  CHECK(half(0, 32, 0, 1) == 0x3c00);
  CHECK(half(0, 0, 32, 2) == 0x3c00);
  CHECK(half(8, 16, 24, 0) == 0x3400);
  CHECK(half(8, 16, 24, 1) == 0x3800);
  CHECK(half(8, 16, 24, 2) == 0x3a00);
  CHECK(half(8, 16, 24, 3) == 0x3c00);

  CHECK(cook(header + payload + "0 0 0\n").error() == TextureCookError::InvalidLookLut);
  CHECK(cook("LUT_1D_SIZE 33\n" + header + payload).error() == TextureCookError::InvalidLookLut);
  CHECK(cook("DOMAIN_MIN -1 0 0\nLUT_3D_SIZE 33\n" + payload).error() == TextureCookError::InvalidLookLut);
  CHECK(cook(header + "nan 0 0\n" + payload.substr(6)).error() == TextureCookError::InvalidLookLut);
  CHECK(cook(header + "1.1 0 0\n" + payload.substr(6)).error() == TextureCookError::InvalidLookLut);
  CHECK(cook(header + "0 0 0\n").error() == TextureCookError::InvalidLookLut);
}

TEST_CASE("Spec 0329: cookTextureRgba8WithMips and cookTextureAstc4x4 round-trip and reject invalid inputs",
          "[asset_system][mip][spec0329]") {
  TempDirGuard dir("spec0329_cook");

  // Multi-mip RGBA8 (8x4 -> 8x4, 4x2, 2x1, 1x1 = 128 + 32 + 8 + 4 = 172 bytes).
  const std::size_t rgbaBytes = static_cast<std::size_t>(textureMipChainByteCount(8, 4, TextureDataLayout::Rgba8, 4));
  REQUIRE(rgbaBytes == 172U);
  std::vector<std::uint8_t> rgbaChain(rgbaBytes);
  for (std::size_t i = 0; i < rgbaBytes; ++i) rgbaChain[i] = static_cast<std::uint8_t>((i * 7 + 3) % 256);
  REQUIRE(cookTextureRgba8WithMips(rgbaChain.data(), rgbaChain.size(), 8, 4, 4, 4, TextureColorSpace::Srgb,
                                   "t/rgba_mips.png", testAssetGuid("t/rgba_mips.png"), dir.path / "r.atex",
                                   dir.path / "r.atex.meta.txt")
              .isOk());
  {
    const std::string raw = readFile(dir.path / "r.atex");
    std::vector<std::byte> b(raw.size());
    for (std::size_t i = 0; i < raw.size(); ++i) b[i] = static_cast<std::byte>(static_cast<unsigned char>(raw[i]));
    const auto dec = decodeTextureArtifact(b);
    REQUIRE(dec.isOk());
    CHECK(dec.value().layout == TextureDataLayout::Rgba8);
    CHECK(dec.value().mipCount == 4U);
    CHECK(dec.value().pixelBytes == rgbaChain);
    const auto meta = parseTextureMetadata(readFile(dir.path / "r.atex.meta.txt"));
    REQUIRE(meta.isOk());
    CHECK(meta.value().layout == TextureDataLayout::Rgba8);
    CHECK(meta.value().mipCount == 4U);
  }
  CHECK(cookTextureRgba8WithMips(rgbaChain.data(), rgbaChain.size() - 1, 8, 4, 4, 4, TextureColorSpace::Unorm,
                                 "t/bad.png", testAssetGuid("t/bad.png"), dir.path / "bad.atex",
                                 dir.path / "bad.atex.meta.txt")
            .error() == TextureCookError::BlockDataSizeMismatch);

  // Full-mip ASTC 4x4 (16x8 -> 5 levels = 208 bytes, schema v5).
  const std::size_t astcBytes = static_cast<std::size_t>(textureMipChainByteCount(16, 8, TextureDataLayout::Astc4x4, 5));
  REQUIRE(astcBytes == 208U);
  std::vector<std::uint8_t> astcChain(astcBytes);
  for (std::size_t i = 0; i < astcBytes; ++i) astcChain[i] = static_cast<std::uint8_t>((i * 11 + 5) % 256);
  REQUIRE(cookTextureAstc4x4(astcChain.data(), astcChain.size(), 16, 8, 5, TextureColorSpace::Srgb, "t/astc.png",
                            testAssetGuid("t/astc.png"), dir.path / "a.atex", dir.path / "a.atex.meta.txt")
              .isOk());
  {
    const std::string raw = readFile(dir.path / "a.atex");
    std::vector<std::byte> b(raw.size());
    for (std::size_t i = 0; i < raw.size(); ++i) b[i] = static_cast<std::byte>(static_cast<unsigned char>(raw[i]));
    const auto peek = peekTextureArtifactHeader(b);
    REQUIRE(peek.isOk());
    CHECK(peek.value().schemaVersion == kAstc4x4TextureArtifactSchemaVersion);
    const auto dec = decodeTextureArtifact(b);
    REQUIRE(dec.isOk());
    CHECK(dec.value().layout == TextureDataLayout::Astc4x4);
    CHECK(dec.value().mipCount == 5U);
    CHECK(dec.value().pixelBytes == astcChain);
    const auto meta = parseTextureMetadata(readFile(dir.path / "a.atex.meta.txt"));
    REQUIRE(meta.isOk());
    CHECK(meta.value().layout == TextureDataLayout::Astc4x4);
    CHECK(meta.value().mipCount == 5U);
  }
  CHECK(cookTextureAstc4x4(astcChain.data(), 16, 6, 4, 1, TextureColorSpace::Unorm, "t/nonalign.png",
                           testAssetGuid("t/nonalign.png"), dir.path / "na.atex", dir.path / "na.atex.meta.txt")
            .error() == TextureCookError::NonAlignedDimensions);
}
