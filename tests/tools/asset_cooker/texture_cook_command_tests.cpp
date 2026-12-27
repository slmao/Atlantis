#include <cook_command.h>
#include <texture_processing.h>
#include "test_catalog_source.h"

#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/asset_system/texture_metadata.h>

#include <catch2/catch_test_macros.hpp>

#include <atomic>
#include <filesystem>
#include <fstream>
#include <random>
#include <sstream>
#include <string>

// Plan 0016 Section D9 (V-item 7): runCookCommand()'s new texture cook
// mode, exercised through the same public entry point every other cook
// mode already is -- real stbi_load() call, real cookTexture() call, a
// real stamp file. tiny_rgba.png/tiny_rgb.png/tiny_grayscale.png/
// corrupted.png (fixtures/) are tiny, hand-constructed, genuinely valid
// (or, for corrupted.png, deliberately invalid) PNG files checked in for
// this test alone.

using atlantis::tools::asset_cooker::test::writeCatalogSourceCovering;
using atlantis::tools::asset_cooker::AssetKind;
using atlantis::tools::asset_cooker::CookCommandRequest;
using atlantis::tools::asset_cooker::runCookCommand;

namespace {

namespace fs = std::filesystem;

// Per-process tag: catch_discover_tests runs each TEST_CASE in its own
// process under ctest -j, and the counter below restarts at 0 in each.
const std::string gProcessTag = std::to_string(std::random_device{}());
std::atomic<int> gScratchCounter{0};

struct TempDirGuard {
  fs::path path;
  explicit TempDirGuard(const std::string& label)
      : path(fs::temp_directory_path() / "atlantis_asset_cooker_texture_cmd_tests" /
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

[[nodiscard]] fs::path fixturePath(const char* name) {
  return fs::path(ATLANTIS_ASSET_COOKER_TEST_FIXTURES_DIR) / name;
}

[[nodiscard]] std::string readFileText(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  REQUIRE(in.is_open());
  std::ostringstream buffer;
  buffer << in.rdbuf();
  return buffer.str();
}

// Builds a CookCommandRequest for texture mode -- assetRoot is the
// fixture directory itself, so relativePath is just the bare filename;
// stampPath's own stem (name) determines the output artifact/metadata
// basename (runCookTextureMode()'s own documented convention).
[[nodiscard]] CookCommandRequest makeTextureRequest(const fs::path& sourcePng, const fs::path& outputDir,
                                                      const std::string& name, const std::string& colorSpace) {
  CookCommandRequest request;
  request.kind = AssetKind::Texture;
  request.sourcePath = sourcePng.string();
  request.assetRoot = sourcePng.parent_path().string();
  request.catalogSourcePath =
      writeCatalogSourceCovering(sourcePng.parent_path(), outputDir / "asset_catalog.txt").string();
  request.outputDir = outputDir.string();
  request.stampPath = (outputDir / (name + ".stamp")).string();
  request.colorSpace = colorSpace;
  return request;
}

}  // namespace

TEST_CASE("runCookCommand cooks a well-formed RGBA texture and writes a stamp", "[asset_cooker][texture]") {
  TempDirGuard dir("rgba_success");
  const auto request = makeTextureRequest(fixturePath("tiny_rgba.png"), dir.path / "out", "checker", "srgb");

  CHECK(runCookCommand(request) == 0);
  CHECK(fs::exists(dir.path / "out" / "checker.atex"));
  CHECK(fs::exists(dir.path / "out" / "checker.atex.meta.txt"));
  CHECK(fs::exists(dir.path / "out" / "checker.stamp"));

  const auto metadata =
      atlantis::asset_system::parseTextureMetadata(readFileText(dir.path / "out" / "checker.atex.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().width == 2);
  CHECK(metadata.value().height == 2);
  CHECK(metadata.value().format == atlantis::asset_system::TextureColorSpace::Srgb);
  CHECK(metadata.value().channelsInFile == 4);
}

TEST_CASE("runCookCommand records the real decoded channel count for an RGB (no-alpha) source, and does not "
          "reject it",
          "[asset_cooker][texture]") {
  TempDirGuard dir("rgb_success");
  const auto request = makeTextureRequest(fixturePath("tiny_rgb.png"), dir.path / "out", "checker_rgb", "unorm");

  CHECK(runCookCommand(request) == 0);
  const auto metadata =
      atlantis::asset_system::parseTextureMetadata(readFileText(dir.path / "out" / "checker_rgb.atex.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().channelsInFile == 3);

  // stbi_load() with desired_channels=4 always produces RGBA8 pixel
  // data regardless of the source's own real channel count -- the
  // artifact itself is still a normal, decodable 4-channel texture.
  const auto artifactBytes = readFileText(dir.path / "out" / "checker_rgb.atex");
  std::vector<std::byte> bytes(artifactBytes.size());
  for (std::size_t i = 0; i < artifactBytes.size(); ++i) {
    bytes[i] = static_cast<std::byte>(static_cast<unsigned char>(artifactBytes[i]));
  }
  const auto decoded = atlantis::asset_system::decodeTextureArtifact(bytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().width == 2);
  CHECK(decoded.value().height == 2);
}

TEST_CASE("runCookCommand records the real decoded channel count for a grayscale source, and does not reject it",
          "[asset_cooker][texture]") {
  TempDirGuard dir("grayscale_success");
  const auto request =
      makeTextureRequest(fixturePath("tiny_grayscale.png"), dir.path / "out", "checker_gray", "unorm");

  CHECK(runCookCommand(request) == 0);
  const auto metadata =
      atlantis::asset_system::parseTextureMetadata(readFileText(dir.path / "out" / "checker_gray.atex.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().channelsInFile == 1);
}

TEST_CASE("runCookCommand fails cleanly on a corrupted PNG source", "[asset_cooker][texture]") {
  TempDirGuard dir("corrupted_source");
  const auto request = makeTextureRequest(fixturePath("corrupted.png"), dir.path / "out", "bad", "unorm");

  CHECK(runCookCommand(request) != 0);
  CHECK_FALSE(fs::exists(dir.path / "out" / "bad.atex"));
  CHECK_FALSE(fs::exists(dir.path / "out" / "bad.stamp"));
}

TEST_CASE("runCookCommand fails cleanly when the PNG source file does not exist", "[asset_cooker][texture]") {
  TempDirGuard dir("missing_source");
  const auto request =
      makeTextureRequest(fixturePath("does_not_exist.png"), dir.path / "out", "missing", "unorm");

  CHECK(runCookCommand(request) != 0);
}

TEST_CASE("runCookCommand rejects an unrecognized --color-space value", "[asset_cooker][texture]") {
  TempDirGuard dir("bad_color_space");
  const auto request = makeTextureRequest(fixturePath("tiny_rgba.png"), dir.path / "out", "checker", "linear");

  CHECK(runCookCommand(request) != 0);
  CHECK_FALSE(fs::exists(dir.path / "out" / "checker.atex"));
}

TEST_CASE("runCookCommand cooking the same source PNG twice under two names/color spaces still shares one AssetId "
          "-- NAME only disambiguates build-output file naming, never asset identity",
          "[asset_cooker][texture]") {
  // Plan 0016's own "Human Review Correction -- 2026-08-24": this is no
  // longer the textured fixture's own mechanism (the fixture now uses
  // two independent, byte-identical source PNGs with two distinct
  // logical paths instead -- see assets/CMakeLists.txt). This case is
  // kept as a regression test for cookTexture()'s own correct, narrower
  // behavior: NAME only disambiguates where the cooker writes its
  // output on disk (BYPRODUCTS collision avoidance); it was never an
  // identity mechanism: both cooks of the same real SOURCE take its one
  // catalog GUID (Plan 0047 P7), so they necessarily still share one
  // AssetId. The bug the Correction fixed was one layer up, in
  // atlantis_add_texture_asset()'s own now-removed collision-detector
  // bypass that let the CMake declaration layer register two named
  // assets against one shared SOURCE as if they were legitimately
  // distinct assets.
  TempDirGuard dir("cooked_twice");
  const fs::path source = fixturePath("tiny_rgba.png");
  const auto unormRequest = makeTextureRequest(source, dir.path / "out", "checker_unorm", "unorm");
  const auto srgbRequest = makeTextureRequest(source, dir.path / "out", "checker_srgb", "srgb");

  CHECK(runCookCommand(unormRequest) == 0);
  CHECK(runCookCommand(srgbRequest) == 0);

  CHECK(fs::exists(dir.path / "out" / "checker_unorm.atex"));
  CHECK(fs::exists(dir.path / "out" / "checker_srgb.atex"));

  const auto unormMetadata = atlantis::asset_system::parseTextureMetadata(
      readFileText(dir.path / "out" / "checker_unorm.atex.meta.txt"));
  const auto srgbMetadata =
      atlantis::asset_system::parseTextureMetadata(readFileText(dir.path / "out" / "checker_srgb.atex.meta.txt"));
  REQUIRE(unormMetadata.isOk());
  REQUIRE(srgbMetadata.isOk());
  CHECK(unormMetadata.value().format == atlantis::asset_system::TextureColorSpace::Unorm);
  CHECK(srgbMetadata.value().format == atlantis::asset_system::TextureColorSpace::Srgb);
  // Both cooked from the same source -- same logical path, same AssetId.
  CHECK(unormMetadata.value().assetId == srgbMetadata.value().assetId);
  CHECK(unormMetadata.value().sourceLogicalPath == srgbMetadata.value().sourceLogicalPath);
}

// Spec 0045: a DDS source cooks its whole mip chain, verbatim, into .atex v3.
TEST_CASE("runCookCommand cooks the string-lights DDS with all 9 levels, byte for byte", "[asset_cooker][texture]") {
  TempDirGuard dir("dds_chain");
  const fs::path source = ATLANTIS_STRINGLIGHTS_DDS_PATH;
  const auto request = makeTextureRequest(source, dir.path / "out", "stringlights", "unorm");
  REQUIRE(runCookCommand(request) == 0);

  const std::string ddsText = readFileText(source);
  REQUIRE(ddsText.size() == 43876);
  const std::string artifactText = readFileText(dir.path / "out" / "stringlights.atex");
  std::vector<std::byte> bytes(artifactText.size());
  for (std::size_t i = 0; i < artifactText.size(); ++i) {
    bytes[i] = static_cast<std::byte>(static_cast<unsigned char>(artifactText[i]));
  }
  const auto decoded = atlantis::asset_system::decodeTextureArtifact(bytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().mipCount == 9);
  REQUIRE(decoded.value().pixelBytes.size() == 43728);
  for (std::size_t i = 0; i < decoded.value().pixelBytes.size(); ++i) {
    if (decoded.value().pixelBytes[i] != static_cast<std::uint8_t>(ddsText[148 + i])) {
      FAIL("chain byte " << i << " differs from the DDS payload");
    }
  }
  const auto metadata =
      atlantis::asset_system::parseTextureMetadata(readFileText(dir.path / "out" / "stringlights.atex.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().mipCount == 9);
}

TEST_CASE("runCookCommand writes mip_count 1 for a PNG source (no mip is generated)", "[asset_cooker][texture]") {
  TempDirGuard dir("png_single_level");
  const auto request = makeTextureRequest(fixturePath("tiny_rgba.png"), dir.path / "out", "checker", "srgb");
  REQUIRE(runCookCommand(request) == 0);
  const auto metadata =
      atlantis::asset_system::parseTextureMetadata(readFileText(dir.path / "out" / "checker.atex.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().mipCount == 1);
}

// Spec 0046 Q8 (ruled 2026-09-26, narrowing Plan 0037 Ruling 4): for a DDS,
// --color-space=srgb cooks a BC7_UNORM (DXGI 99) file as sRGB, blocks
// untouched; any other value, or none, leaves the file's own DXGI tag in
// force. The string-lights fixture is tagged DXGI 99.
TEST_CASE("runCookCommand: --color-space=srgb overrides a DDS's DXGI 99 tag; unorm or no flag keeps the file's tag",
          "[asset_cooker][texture]") {
  const fs::path source = ATLANTIS_STRINGLIGHTS_DDS_PATH;
  const std::string ddsText = readFileText(source);
  REQUIRE(static_cast<unsigned char>(ddsText[128]) == 99);  // BC7_UNORM
  const auto cookAs = [&](const std::string& label, const std::string& colorSpace) {
    TempDirGuard dir("dds_color_space_" + label);
    const auto request = makeTextureRequest(source, dir.path / "out", "stringlights", colorSpace);
    REQUIRE(runCookCommand(request) == 0);
    const std::string artifactText = readFileText(dir.path / "out" / "stringlights.atex");
    std::vector<std::byte> bytes(artifactText.size());
    for (std::size_t i = 0; i < artifactText.size(); ++i) {
      bytes[i] = static_cast<std::byte>(static_cast<unsigned char>(artifactText[i]));
    }
    const auto decoded = atlantis::asset_system::decodeTextureArtifact(bytes);
    REQUIRE(decoded.isOk());
    const auto metadata =
        atlantis::asset_system::parseTextureMetadata(readFileText(dir.path / "out" / "stringlights.atex.meta.txt"));
    REQUIRE(metadata.isOk());
    CHECK(metadata.value().format == decoded.value().colorSpace);
    return decoded.value();
  };
  const auto srgb = cookAs("srgb", "srgb");
  const auto unorm = cookAs("unorm", "unorm");
  const auto none = cookAs("none", "");
  CHECK(srgb.colorSpace == atlantis::asset_system::TextureColorSpace::Srgb);
  CHECK(unorm.colorSpace == atlantis::asset_system::TextureColorSpace::Unorm);
  CHECK(none.colorSpace == atlantis::asset_system::TextureColorSpace::Unorm);
  CHECK(srgb.pixelBytes == none.pixelBytes);  // only the tag changes
}

TEST_CASE("Spec 0329: mipmap generator preserves sRGB linearity, normal unit length, and NPOT halving",
          "[asset_cooker][texture][spec0329]") {
  using atlantis::asset_system::TextureColorSpace;
  using atlantis::tools::asset_cooker::generateMipChainRgba8;
  using atlantis::tools::asset_cooker::TextureUsage;

  // 1. sRGB checkerboard (0 and 255): linear average 0.5 encodes back to ~188 sRGB, never 128.
  const std::array<std::uint8_t, 2 * 2 * 4> checker = {
      0, 0, 0, 255,       255, 255, 255, 255,
      255, 255, 255, 255, 0, 0, 0, 255,
  };
  const auto srgbChain = generateMipChainRgba8(checker.data(), 2, 2, TextureColorSpace::Srgb, TextureUsage::Color, true);
  REQUIRE(srgbChain.mipCount == 2U);
  const std::uint8_t* mip1 = srgbChain.bytes.data() + 16;
  CHECK(mip1[0] >= 186U);
  CHECK(mip1[0] <= 190U);
  CHECK(mip1[3] == 255U);

  // 2. Normal map: opposite X tilts (+0.8, 0, 0.6) and (-0.8, 0, 0.6) average to (0, 0, 0.6) -> renormalized (0, 0, 1).
  const std::uint8_t nxPos = static_cast<std::uint8_t>(std::lround((0.8f * 0.5f + 0.5f) * 255.0f));
  const std::uint8_t nxNeg = static_cast<std::uint8_t>(std::lround((-0.8f * 0.5f + 0.5f) * 255.0f));
  const std::uint8_t nzVal = static_cast<std::uint8_t>(std::lround((0.6f * 0.5f + 0.5f) * 255.0f));
  const std::array<std::uint8_t, 2 * 2 * 4> normals = {
      nxPos, 128, nzVal, 255,  nxNeg, 128, nzVal, 255,
      nxPos, 128, nzVal, 255,  nxNeg, 128, nzVal, 255,
  };
  const auto nrmChain = generateMipChainRgba8(normals.data(), 2, 2, TextureColorSpace::Unorm, TextureUsage::Normal, true);
  REQUIRE(nrmChain.mipCount == 2U);
  const std::uint8_t* nMip1 = nrmChain.bytes.data() + 16;
  CHECK(nMip1[0] >= 127U);
  CHECK(nMip1[0] <= 128U);
  CHECK(nMip1[1] >= 127U);
  CHECK(nMip1[1] <= 128U);
  CHECK(nMip1[2] == 255U);  // renormalized Z = +1.0

  // 3. NPOT 5x3 -> 5x3 (60 B), 2x1 (8 B), 1x1 (4 B) = 72 B total, 3 levels.
  std::vector<std::uint8_t> npot(5 * 3 * 4, 200U);
  const auto npotChain = generateMipChainRgba8(npot.data(), 5, 3, TextureColorSpace::Unorm, TextureUsage::Data, true);
  CHECK(npotChain.mipCount == 3U);
  CHECK(npotChain.bytes.size() == 72U);
  CHECK(npotChain.bytes.back() == 200U);
}

TEST_CASE("Spec 0329: BC7 and ASTC 4x4 encoders are deterministic across thread counts",
          "[asset_cooker][texture][spec0329]") {
  using atlantis::asset_system::TextureColorSpace;
  using atlantis::tools::asset_cooker::encodeAstc4x4MipChain;
  using atlantis::tools::asset_cooker::encodeBc7MipChain;
  using atlantis::tools::asset_cooker::generateMipChainRgba8;
  using atlantis::tools::asset_cooker::TextureUsage;

  std::vector<std::uint8_t> pixels(32 * 32 * 4);
  for (std::size_t i = 0; i < pixels.size(); ++i) pixels[i] = static_cast<std::uint8_t>((i * 37 + 13) % 256);
  const auto chain = generateMipChainRgba8(pixels.data(), 32, 32, TextureColorSpace::Srgb, TextureUsage::Color, true);
  REQUIRE(chain.mipCount == 6U);

  const auto bc7T1 = encodeBc7MipChain(chain, TextureColorSpace::Srgb, TextureUsage::Color, 1U);
  const auto bc7T4 = encodeBc7MipChain(chain, TextureColorSpace::Srgb, TextureUsage::Color, 4U);
  CHECK(bc7T1 == bc7T4);
  CHECK(bc7T1.size() == atlantis::asset_system::textureMipChainByteCount(
                            32, 32, atlantis::asset_system::TextureDataLayout::Bc7, 6U));

  const auto astcT1 = encodeAstc4x4MipChain(chain, TextureColorSpace::Srgb, TextureUsage::Color, 1U);
  const auto astcT4 = encodeAstc4x4MipChain(chain, TextureColorSpace::Srgb, TextureUsage::Color, 4U);
  REQUIRE(astcT1.isOk());
  REQUIRE(astcT4.isOk());
  CHECK(astcT1.value() == astcT4.value());
  CHECK(astcT1.value().size() == bc7T1.size());
}

TEST_CASE("Spec 0329: runCookCommand routes windows/linux to BC7, android/macos/ios to ASTC 4x4, handles fallback and DDS refusal",
          "[asset_cooker][texture][spec0329]") {
  using atlantis::asset_system::decodeTextureArtifact;
  using atlantis::asset_system::kAstc4x4TextureArtifactSchemaVersion;
  using atlantis::asset_system::kTextureArtifactSchemaVersion;
  using atlantis::asset_system::parseTextureMetadata;
  using atlantis::asset_system::peekTextureArtifactHeader;
  using atlantis::asset_system::TextureDataLayout;

  const fs::path png64 = ATLANTIS_TEST_4ALIGNED_PNG_PATH;
  const auto cookAutoPlatform = [&](const std::string& platform) {
    TempDirGuard dir("auto_" + platform);
    CookCommandRequest req = makeTextureRequest(png64, dir.path / "out", "tex", "srgb");
    req.textureFormat = "auto";
    req.targetPlatform = platform;
    req.generateMips = true;
    REQUIRE(runCookCommand(req) == 0);
    const std::string raw = readFileText(dir.path / "out" / "tex.atex");
    std::vector<std::byte> bytes(raw.size());
    for (std::size_t i = 0; i < raw.size(); ++i) bytes[i] = static_cast<std::byte>(static_cast<unsigned char>(raw[i]));
    const auto peek = peekTextureArtifactHeader(bytes);
    const auto dec = decodeTextureArtifact(bytes);
    const auto meta = parseTextureMetadata(readFileText(dir.path / "out" / "tex.atex.meta.txt"));
    REQUIRE(peek.isOk());
    REQUIRE(dec.isOk());
    REQUIRE(meta.isOk());
    CHECK(dec.value().mipCount == 7U);  // 64x64 full chain
    CHECK(meta.value().mipCount == 7U);
    CHECK(meta.value().layout == dec.value().layout);
    return std::pair{peek.value().schemaVersion, dec.value().layout};
  };

  for (const std::string desktop : {"windows", "linux"}) {
    const auto [schema, layout] = cookAutoPlatform(desktop);
    CHECK(schema == kTextureArtifactSchemaVersion);
    CHECK(layout == TextureDataLayout::Bc7);
  }
  for (const std::string mobileApple : {"android", "macos", "ios"}) {
    const auto [schema, layout] = cookAutoPlatform(mobileApple);
    CHECK(schema == kAstc4x4TextureArtifactSchemaVersion);
    CHECK(layout == TextureDataLayout::Astc4x4);
  }

  // Non-4-aligned 2x2 PNG falls back gracefully to multi-mip Rgba8 unless --strict-compression is set.
  {
    TempDirGuard dir("non_aligned_fallback");
    CookCommandRequest req = makeTextureRequest(fixturePath("tiny_rgba.png"), dir.path / "out", "tiny", "srgb");
    req.textureFormat = "bc7";
    req.generateMips = true;
    REQUIRE(runCookCommand(req) == 0);
    const auto meta = parseTextureMetadata(readFileText(dir.path / "out" / "tiny.atex.meta.txt"));
    REQUIRE(meta.isOk());
    CHECK(meta.value().layout == TextureDataLayout::Rgba8);
    CHECK(meta.value().mipCount == 2U);  // 2x2 -> 1x1

    req.strictCompression = true;
    CHECK(runCookCommand(req) != 0);
  }

  // Pre-compressed BC7 .dds refuses astc4x4 target cleanly.
  {
    TempDirGuard dir("dds_astc_refuse");
    CookCommandRequest req = makeTextureRequest(ATLANTIS_STRINGLIGHTS_DDS_PATH, dir.path / "out", "sl", "srgb");
    req.textureFormat = "astc4x4";
    CHECK(runCookCommand(req) != 0);
  }
}

TEST_CASE("Spec 0336: cook-texture-array packs uniform slices into .atex v6 + metadata v5 and rejects mismatched sizes",
          "[asset_cooker][texture][spec0336]") {
  using atlantis::asset_system::decodeTextureArtifact;
  using atlantis::asset_system::kArrayTextureArtifactSchemaVersion;
  using atlantis::asset_system::parseTextureMetadata;
  using atlantis::asset_system::peekTextureArtifactHeader;
  using atlantis::asset_system::TextureDataLayout;
  using atlantis::tools::asset_cooker::parseCookArguments;

  const fs::path png64 = ATLANTIS_TEST_4ALIGNED_PNG_PATH;
  const fs::path png2 = fixturePath("tiny_rgba.png");
  TempDirGuard dir("cook_tex_array");
  const fs::path outAtex = dir.path / "terrain.atex";
  const fs::path outMeta = dir.path / "terrain.atex.meta.txt";

  CookCommandRequest req;
  std::ostringstream err;
  const std::string inputs = png64.generic_string() + "," + png64.generic_string() + "," + png64.generic_string();
  REQUIRE(parseCookArguments({"cook-texture-array", "--inputs", inputs, "--color-space", "srgb", "--texture-format",
                              "bc7", "--generate-mips", "on", "--guid", "11111111-1111-4111-8111-111111111111",
                              "--logical-path", "textures/terrain_array.texarray.txt", "--out-artifact",
                              outAtex.generic_string(), "--out-meta", outMeta.generic_string()},
                             req, err));
  REQUIRE(runCookCommand(req) == 0);

  const std::string raw = readFileText(outAtex);
  std::vector<std::byte> bytes(raw.size());
  for (std::size_t i = 0; i < raw.size(); ++i) bytes[i] = static_cast<std::byte>(static_cast<unsigned char>(raw[i]));
  const auto peek = peekTextureArtifactHeader(bytes);
  const auto dec = decodeTextureArtifact(bytes);
  const auto meta = parseTextureMetadata(readFileText(outMeta));
  REQUIRE(peek.isOk());
  REQUIRE(dec.isOk());
  REQUIRE(meta.isOk());
  CHECK(peek.value().schemaVersion == kArrayTextureArtifactSchemaVersion);
  CHECK(dec.value().isArray);
  CHECK(dec.value().arrayLayers == 3U);
  CHECK(dec.value().layout == TextureDataLayout::Bc7);
  CHECK(dec.value().mipCount == 7U);
  CHECK(meta.value().isArray);
  CHECK(meta.value().arrayLayers == 3U);

  // Mismatched slice dimensions must fail cleanly.
  CookCommandRequest badReq = req;
  badReq.arrayInputs = {png64.generic_string(), png2.generic_string()};
  CHECK(runCookCommand(badReq) != 0);
}
