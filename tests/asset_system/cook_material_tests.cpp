#include <atlantis/asset_system/cook_material.h>

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/load_material.h>
#include <atlantis/asset_system/material_source.h>
#include <atlantis/asset_system/material_artifact.h>
#include <atlantis/asset_system/material_metadata.h>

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
      : path(fs::temp_directory_path() / "atlantis_cook_material_tests" /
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

void writeFile(const fs::path& path, const std::string& content) {
  fs::create_directories(path.parent_path());
  std::ofstream out(path, std::ios::binary | std::ios::trunc);
  out << content;
}

[[nodiscard]] std::string readFile(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  std::ostringstream buffer;
  buffer << in.rdbuf();
  return buffer.str();
}

constexpr std::string_view kValidSource =
    "atlantis_material_source_version: 10\n"
    "kind: unlit_textured\n"
    "texture: 2b1e4c4d-54ac-814e-bbd5-68707192b012\n"
    "filter: linear\n"
    "address_mode: repeat\n";

constexpr std::string_view kValidPbrSource =
    "atlantis_material_source_version: 10\n"
    "kind: pbr_direct_lit\n"
    "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
    "filter: linear\n"
    "address_mode: repeat\n"
    "base_color_factor: 0.8 0.2 0.1 1.0\n"
    "metallic_factor: 0.5\n"
    "roughness_factor: 0.25\n";

}  // namespace

TEST_CASE("cookMaterial writes a well-formed artifact/metadata pair", "[asset_system][material]") {
  TempDirGuard dir("success");
  const fs::path sourcePath = dir.path / "unlit_textured_quad.material.txt";
  writeFile(sourcePath, std::string(kValidSource));

  const fs::path artifactPath = dir.path / "unlit_textured_quad.amaterial";
  const fs::path metadataPath = dir.path / "unlit_textured_quad.amaterial.meta.txt";

  const auto result = cookMaterial(sourcePath.string(), "materials/unlit_textured_quad.material.txt",
                                    testAssetGuid("materials/unlit_textured_quad.material.txt"),
                                    artifactPath.string(), metadataPath.string());
  REQUIRE(result.isOk());
  REQUIRE(fs::exists(artifactPath));
  REQUIRE(fs::exists(metadataPath));

  const std::string artifactText = readFile(artifactPath);
  std::vector<std::byte> artifactBytes(artifactText.size());
  for (std::size_t i = 0; i < artifactText.size(); ++i) {
    artifactBytes[i] = static_cast<std::byte>(static_cast<unsigned char>(artifactText[i]));
  }
  const auto decoded = decodeMaterialArtifact(artifactBytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().kind == MaterialKind::UnlitTextured);
  CHECK(decoded.value().textureAsset == assetKey(testAssetGuid("textures/textured_quad_source_unorm.png")));
  CHECK(decoded.value().filter == MaterialSamplerFilter::Linear);
  CHECK(decoded.value().addressMode == MaterialSamplerAddressMode::Repeat);

  const auto metadata = parseMaterialMetadata(readFile(metadataPath));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().sourceLogicalPath == "materials/unlit_textured_quad.material.txt");
  CHECK(metadata.value().assetId == assetKey(testAssetGuid("materials/unlit_textured_quad.material.txt")));
  CHECK(metadata.value().kind == MaterialKind::UnlitTextured);
  CHECK(metadata.value().textureAsset == assetKey(testAssetGuid("textures/textured_quad_source_unorm.png")));
}

TEST_CASE("cookMaterial reports SourceFileUnreadable for a missing source file", "[asset_system][material]") {
  TempDirGuard dir("source_unreadable");
  const auto result = cookMaterial((dir.path / "does_not_exist.material.txt").string(), "materials/foo.material.txt",
                                    testAssetGuid("materials/foo.material.txt"),
                                    (dir.path / "a.amaterial").string(), (dir.path / "a.amaterial.meta.txt").string());
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialCookError::SourceFileUnreadable);
}

TEST_CASE("cookMaterial reports SourceParseFailed for a malformed source", "[asset_system][material]") {
  TempDirGuard dir("source_parse_failed");
  const fs::path sourcePath = dir.path / "bad.material.txt";
  writeFile(sourcePath, "not a valid material source\n");

  const auto result = cookMaterial(sourcePath.string(), "materials/bad.material.txt",
                                    testAssetGuid("materials/bad.material.txt"),
                                    (dir.path / "a.amaterial").string(), (dir.path / "a.amaterial.meta.txt").string());
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialCookError::SourceParseFailed);
}

TEST_CASE("cookMaterial rejects every malformed logical path normalizeLogicalPath() itself rejects",
          "[asset_system][material]") {
  TempDirGuard dir("logical_path_invalid");
  const fs::path sourcePath = dir.path / "unlit_textured_quad.material.txt";
  writeFile(sourcePath, std::string(kValidSource));

  const auto reject = [&](const std::string& malformedPath) {
    const auto result = cookMaterial(sourcePath.string(), malformedPath, testAssetGuid(malformedPath), (dir.path / "a.amaterial").string(),
                                      (dir.path / "a.amaterial.meta.txt").string());
    REQUIRE(result.isErr());
    CHECK(result.error() == MaterialCookError::LogicalPathInvalid);
    CHECK_FALSE(fs::exists(dir.path / "a.amaterial"));
  };

  SECTION("empty path") { reject(""); }
  SECTION("absolute POSIX-style path") { reject("/materials/a.material.txt"); }
  SECTION("Windows drive-letter prefix") { reject("C:\\materials\\a.material.txt"); }
  SECTION("'..' escaping the asset root") { reject("../a.material.txt"); }
}

TEST_CASE("cookMaterial rejects a source naming its texture by a malformed GUID (Plan 0047 P9)",
          "[asset_system][material]") {
  TempDirGuard dir("texture_logical_path_invalid");
  const fs::path sourcePath = dir.path / "bad_texture_ref.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: unlit_textured\n"
            "texture: textures/not_a_guid.png\n"
            "filter: linear\n"
            "address_mode: repeat\n");

  const auto result = cookMaterial(sourcePath.string(), "materials/bad_texture_ref.material.txt",
                                    testAssetGuid("materials/bad_texture_ref.material.txt"),
                                    (dir.path / "a.amaterial").string(), (dir.path / "a.amaterial.meta.txt").string());
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialCookError::SourceParseFailed);
}

TEST_CASE("cookMaterial reports AtomicWriteFailed when the artifact output path is a directory",
          "[asset_system][material]") {
  TempDirGuard dir("atomic_write_failed");
  const fs::path sourcePath = dir.path / "unlit_textured_quad.material.txt";
  writeFile(sourcePath, std::string(kValidSource));

  const fs::path artifactPath = dir.path / "a.amaterial";
  fs::create_directories(artifactPath);

  const auto result = cookMaterial(sourcePath.string(), "materials/unlit_textured_quad.material.txt",
                                    testAssetGuid("materials/unlit_textured_quad.material.txt"),
                                    artifactPath.string(), (dir.path / "a.amaterial.meta.txt").string());
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialCookError::AtomicWriteFailed);
}

TEST_CASE("cookMaterial is deterministic -- cooking the same source twice produces identical output",
          "[asset_system][material]") {
  TempDirGuard dir("determinism");
  const fs::path sourcePath = dir.path / "unlit_textured_quad.material.txt";
  writeFile(sourcePath, std::string(kValidSource));

  const auto firstResult =
      cookMaterial(sourcePath.string(), "materials/unlit_textured_quad.material.txt",
                   testAssetGuid("materials/unlit_textured_quad.material.txt"),
                   (dir.path / "first.amaterial").string(), (dir.path / "first.amaterial.meta.txt").string());
  REQUIRE(firstResult.isOk());
  const auto secondResult =
      cookMaterial(sourcePath.string(), "materials/unlit_textured_quad.material.txt",
                   testAssetGuid("materials/unlit_textured_quad.material.txt"),
                   (dir.path / "second.amaterial").string(), (dir.path / "second.amaterial.meta.txt").string());
  REQUIRE(secondResult.isOk());

  CHECK(readFile(dir.path / "first.amaterial") == readFile(dir.path / "second.amaterial"));
  CHECK(readFile(dir.path / "first.amaterial.meta.txt") == readFile(dir.path / "second.amaterial.meta.txt"));
}

TEST_CASE("cookMaterial writes a well-formed PbrDirectLit artifact/metadata pair with its own PBR parameters",
          "[asset_system][material]") {
  TempDirGuard dir("pbr_success");
  const fs::path sourcePath = dir.path / "pbr_dielectric_rough.material.txt";
  writeFile(sourcePath, std::string(kValidPbrSource));

  const fs::path artifactPath = dir.path / "pbr_dielectric_rough.amaterial";
  const fs::path metadataPath = dir.path / "pbr_dielectric_rough.amaterial.meta.txt";

  const auto result = cookMaterial(sourcePath.string(), "materials/pbr_dielectric_rough.material.txt",
                                    testAssetGuid("materials/pbr_dielectric_rough.material.txt"),
                                    artifactPath.string(), metadataPath.string());
  REQUIRE(result.isOk());

  const std::string artifactText = readFile(artifactPath);
  std::vector<std::byte> artifactBytes(artifactText.size());
  for (std::size_t i = 0; i < artifactText.size(); ++i) {
    artifactBytes[i] = static_cast<std::byte>(static_cast<unsigned char>(artifactText[i]));
  }
  const auto decoded = decodeMaterialArtifact(artifactBytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().kind == MaterialKind::PbrDirectLit);
  CHECK(decoded.value().baseColorFactor[0] == 0.8f);
  CHECK(decoded.value().baseColorFactor[1] == 0.2f);
  CHECK(decoded.value().baseColorFactor[2] == 0.1f);
  CHECK(decoded.value().baseColorFactor[3] == 1.0f);
  CHECK(decoded.value().metallicFactor == 0.5f);
  CHECK(decoded.value().roughnessFactor == 0.25f);

  const auto metadata = parseMaterialMetadata(readFile(metadataPath));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().kind == MaterialKind::PbrDirectLit);
  CHECK(metadata.value().baseColorFactor[0] == 0.8f);
  CHECK(metadata.value().metallicFactor == 0.5f);
  CHECK(metadata.value().roughnessFactor == 0.25f);
}

TEST_CASE("cookMaterial reports BaseColorFactorOutOfRange for a baseColorFactor component above 1.0",
          "[asset_system][material]") {
  TempDirGuard dir("base_color_out_of_range");
  const fs::path sourcePath = dir.path / "bad.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: pbr_direct_lit\n"
            "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1.5 0.2 0.1 1.0\n"
            "metallic_factor: 0.5\n"
            "roughness_factor: 0.25\n");

  const auto result = cookMaterial(sourcePath.string(), "materials/bad.material.txt",
                                    testAssetGuid("materials/bad.material.txt"),
                                    (dir.path / "a.amaterial").string(), (dir.path / "a.amaterial.meta.txt").string());
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialCookError::BaseColorFactorOutOfRange);
  CHECK_FALSE(fs::exists(dir.path / "a.amaterial"));
}

TEST_CASE("cookMaterial reports MaterialFactorOutOfRange for a negative metallic_factor",
          "[asset_system][material]") {
  TempDirGuard dir("metallic_out_of_range");
  const fs::path sourcePath = dir.path / "bad.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: pbr_direct_lit\n"
            "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1.0 1.0 1.0 1.0\n"
            "metallic_factor: -0.1\n"
            "roughness_factor: 0.25\n");

  const auto result = cookMaterial(sourcePath.string(), "materials/bad.material.txt",
                                    testAssetGuid("materials/bad.material.txt"),
                                    (dir.path / "a.amaterial").string(), (dir.path / "a.amaterial.meta.txt").string());
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialCookError::MaterialFactorOutOfRange);
  CHECK_FALSE(fs::exists(dir.path / "a.amaterial"));
}

TEST_CASE("cookMaterial reports MaterialFactorOutOfRange for a roughness_factor above 1.0",
          "[asset_system][material]") {
  TempDirGuard dir("roughness_out_of_range");
  const fs::path sourcePath = dir.path / "bad.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: pbr_direct_lit\n"
            "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1.0 1.0 1.0 1.0\n"
            "metallic_factor: 0.5\n"
            "roughness_factor: 1.1\n");

  const auto result = cookMaterial(sourcePath.string(), "materials/bad.material.txt",
                                    testAssetGuid("materials/bad.material.txt"),
                                    (dir.path / "a.amaterial").string(), (dir.path / "a.amaterial.meta.txt").string());
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialCookError::MaterialFactorOutOfRange);
  CHECK_FALSE(fs::exists(dir.path / "a.amaterial"));
}

// ---------------------------------------------------------------------------
// Plan 0041 Milestone 1 (Spec 0041 R2, ruling O2): emissive's own range,
// [0, 65504] and finite -- not [0, 1].
// ---------------------------------------------------------------------------

namespace {

[[nodiscard]] atlantis::Result<std::monostate, MaterialCookError> cookWithEmissive(const fs::path& dir,
                                                                                  const std::string& emissive) {
  const fs::path sourcePath = dir / "emissive.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: pbr_direct_lit\n"
            "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1.0 1.0 1.0 1.0\n"
            "metallic_factor: 0.0\n"
            "roughness_factor: 0.5\n"
            "emissive_factor: " +
                emissive + "\n");
  return cookMaterial(sourcePath.string(), "materials/emissive.material.txt", testAssetGuid("materials/emissive.material.txt"), (dir / "e.amaterial").string(),
                      (dir / "e.amaterial.meta.txt").string());
}

}  // namespace

TEST_CASE("cookMaterial accepts emissive components across [0, 65504], including Bistro-range HDR values",
          "[asset_system][material][emissive]") {
  for (const std::string emissive : {"0 0 0", "1 1 1", "100 40 0.05", "65504 65504 65504"}) {
    INFO("emissive_factor: " << emissive);
    TempDirGuard dir("emissive_in_range");
    const auto result = cookWithEmissive(dir.path, emissive);
    CHECK(result.isOk());
  }
}

TEST_CASE("cookMaterial reports EmissiveFactorOutOfRange for a negative, non-finite or above-65504 component",
          "[asset_system][material][emissive]") {
  for (const std::string emissive : {"-0.5 0 0", "0 nan 0", "0 0 inf", "65504.5 0 0", "70000 1 1"}) {
    INFO("emissive_factor: " << emissive);
    TempDirGuard dir("emissive_out_of_range");
    const auto result = cookWithEmissive(dir.path, emissive);
    REQUIRE(result.isErr());
    CHECK(result.error() == MaterialCookError::EmissiveFactorOutOfRange);
    CHECK_FALSE(fs::exists(dir.path / "e.amaterial"));
  }
}

TEST_CASE("cookMaterial carries emissive_factor into both the artifact and the metadata",
          "[asset_system][material][emissive]") {
  TempDirGuard dir("emissive_both_outputs");
  REQUIRE(cookWithEmissive(dir.path, "20 0.8 0").isOk());

  const std::string artifactText = readFile(dir.path / "e.amaterial");
  const std::vector<std::byte> artifactBytes(reinterpret_cast<const std::byte*>(artifactText.data()),
                                             reinterpret_cast<const std::byte*>(artifactText.data()) +
                                                 artifactText.size());
  const auto decoded = decodeMaterialArtifact(artifactBytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().emissiveFactor[0] == 20.0f);
  CHECK(decoded.value().emissiveFactor[1] == 0.8f);

  const auto metadata = parseMaterialMetadata(readFile(dir.path / "e.amaterial.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().emissiveFactor[0] == 20.0f);
  CHECK(metadata.value().emissiveFactor[1] == 0.8f);
}

// ---------------------------------------------------------------------------
// Plan 0042 Milestone 1 (Spec 0042 R1): alpha_cutoff is an ordinary [0, 1]
// factor; alpha_mode/alpha_cutoff reach both outputs.
// ---------------------------------------------------------------------------

namespace {

[[nodiscard]] atlantis::Result<std::monostate, MaterialCookError> cookWithAlpha(const fs::path& dir,
                                                                               const std::string& alphaLines) {
  const fs::path sourcePath = dir / "alpha.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: pbr_direct_lit\n"
            "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1.0 1.0 1.0 1.0\n"
            "metallic_factor: 0.0\n"
            "roughness_factor: 0.5\n" +
                alphaLines);
  return cookMaterial(sourcePath.string(), "materials/alpha.material.txt", testAssetGuid("materials/alpha.material.txt"), (dir / "a.amaterial").string(),
                      (dir / "a.amaterial.meta.txt").string());
}

}  // namespace

TEST_CASE("cookMaterial accepts alpha_cutoff across [0, 1]", "[asset_system][material][transparency]") {
  for (const std::string cutoff : {"0", "0.5", "1"}) {
    INFO("alpha_cutoff: " << cutoff);
    TempDirGuard dir("alpha_cutoff_in_range");
    CHECK(cookWithAlpha(dir.path, "alpha_mode: mask\nalpha_cutoff: " + cutoff + "\n").isOk());
  }
}

TEST_CASE("cookMaterial reports MaterialFactorOutOfRange for an alpha_cutoff outside [0, 1] or non-finite",
          "[asset_system][material][transparency]") {
  for (const std::string cutoff : {"-0.1", "1.01", "nan", "inf"}) {
    INFO("alpha_cutoff: " << cutoff);
    TempDirGuard dir("alpha_cutoff_out_of_range");
    const auto result = cookWithAlpha(dir.path, "alpha_mode: mask\nalpha_cutoff: " + cutoff + "\n");
    REQUIRE(result.isErr());
    CHECK(result.error() == MaterialCookError::MaterialFactorOutOfRange);
    CHECK_FALSE(fs::exists(dir.path / "a.amaterial"));
  }
}

TEST_CASE("cookMaterial carries alpha_mode and alpha_cutoff into both the artifact and the metadata",
          "[asset_system][material][transparency]") {
  TempDirGuard dir("alpha_both_outputs");
  REQUIRE(cookWithAlpha(dir.path, "alpha_mode: mask\nalpha_cutoff: 0.3\n").isOk());

  const std::string artifactText = readFile(dir.path / "a.amaterial");
  const std::vector<std::byte> artifactBytes(reinterpret_cast<const std::byte*>(artifactText.data()),
                                             reinterpret_cast<const std::byte*>(artifactText.data()) +
                                                 artifactText.size());
  const auto decoded = decodeMaterialArtifact(artifactBytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().alphaMode == MaterialAlphaMode::Mask);
  CHECK(decoded.value().alphaCutoff == 0.3f);

  const auto metadata = parseMaterialMetadata(readFile(dir.path / "a.amaterial.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().alphaMode == MaterialAlphaMode::Mask);
  CHECK(metadata.value().alphaCutoff == 0.3f);

  TempDirGuard blendDir("alpha_blend_outputs");
  REQUIRE(cookWithAlpha(blendDir.path, "alpha_mode: blend\n").isOk());
  const auto blendMetadata = parseMaterialMetadata(readFile(blendDir.path / "a.amaterial.meta.txt"));
  REQUIRE(blendMetadata.isOk());
  CHECK(blendMetadata.value().alphaMode == MaterialAlphaMode::Blend);
  CHECK(blendMetadata.value().alphaCutoff == 0.5f);
}

// ---------------------------------------------------------------------------
// Plan 0046 Milestone 1 (ADR-0096): emissive_texture resolves to an AssetId
// in both outputs, `0` when absent; a malformed path is LogicalPathInvalid.
// ---------------------------------------------------------------------------

TEST_CASE("cookMaterial carries emissive_texture's AssetId into both the artifact and the metadata",
          "[asset_system][material][emissive]") {
  TempDirGuard dir("emissive_texture_outputs");
  REQUIRE(cookWithAlpha(dir.path, "emissive_factor: 100 100 100\nemissive_texture: 09233e04-fe3c-8d67-bee7-46e2e823b0cc\n").isOk());
  const AssetId expected = assetKey(testAssetGuid("textures/glow.dds"));

  const std::string artifactText = readFile(dir.path / "a.amaterial");
  const std::vector<std::byte> artifactBytes(reinterpret_cast<const std::byte*>(artifactText.data()),
                                             reinterpret_cast<const std::byte*>(artifactText.data()) +
                                                 artifactText.size());
  const auto decoded = decodeMaterialArtifact(artifactBytes);
  REQUIRE(decoded.isOk());
  CHECK(decoded.value().emissiveTexture == expected);

  const auto metadata = parseMaterialMetadata(readFile(dir.path / "a.amaterial.meta.txt"));
  REQUIRE(metadata.isOk());
  CHECK(metadata.value().emissiveTexture == expected);

  TempDirGuard noneDir("emissive_texture_absent");
  REQUIRE(cookWithAlpha(noneDir.path, "").isOk());
  const auto noneMetadata = parseMaterialMetadata(readFile(noneDir.path / "a.amaterial.meta.txt"));
  REQUIRE(noneMetadata.isOk());
  CHECK(noneMetadata.value().emissiveTexture == 0);
}

TEST_CASE("cookMaterial rejects an emissive_texture that is not a GUID (Plan 0047 P9)",
          "[asset_system][material][emissive]") {
  TempDirGuard dir("emissive_texture_bad_path");
  const auto result = cookWithAlpha(dir.path, "emissive_texture: ../escape.dds\n");
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialCookError::SourceParseFailed);
  CHECK_FALSE(fs::exists(dir.path / "a.amaterial"));
}

TEST_CASE("packed material versions match the binding and catalog", "[asset_system][material]") {
  TempDirGuard dir("packed_versions");
  const auto sourcePath = dir.path / "surface.material.txt";
  const auto artifactPath = dir.path / "surface.amaterial";
  const auto metadataPath = dir.path / "surface.amaterial.meta.txt";
  const auto guid = testAssetGuid("surface");
  const auto packed = testAssetGuid("packed");
  auto recipe = parseMaterialSource(kValidPbrSource).value();
  const auto unbound = serializeMaterialSource(recipe);
  auto cook = [&](std::string_view source) {
    writeFile(sourcePath, std::string(source));
    REQUIRE(cookMaterial(sourcePath.string(), "surface.material.txt", guid, artifactPath.string(),
                         metadataPath.string()).isOk());
  };
  cook(unbound);
  const auto oldArtifact = readFile(artifactPath);
  const auto oldMetadata = readFile(metadataPath);
  CHECK(oldArtifact.size() == kMaterialArtifactHeaderSizeBytes);
  CHECK(oldMetadata.starts_with("atlantis_material_metadata_version: 9"));
  recipe.metallicRoughnessMapAsset = packed;
  const auto bound = serializeMaterialSource(recipe);
  CHECK(bound.starts_with("atlantis_material_source_version: 11"));
  CHECK(bound.ends_with("metallic_roughness_map_asset: " + toString(packed) + "\n"));
  CHECK(parseMaterialSource(bound).value().metallicRoughnessMapAsset == packed);
  CHECK(parseMaterialSource(bound + "roughness_factor: 1\n").isErr());

  cook(bound);
  const auto newArtifact = readFile(artifactPath);
  const auto newMetadata = readFile(metadataPath);
  CHECK(newArtifact.size() == oldArtifact.size() + sizeof(AssetId));
  CHECK(newMetadata.starts_with("atlantis_material_metadata_version: 10"));
  CHECK(newMetadata.find("metallic_roughness_map_asset_id: ") != std::string::npos);
  AssetCatalogRecord record;
  record.guid = guid;
  record.assetId = assetKey(guid);
  record.type = CatalogAssetType::Material;
  record.artifactSchema = kMappedMaterialArtifactSchemaVersion;
  const auto loaded = loadMaterialAsset(artifactPath, metadataPath, &record);
  REQUIRE(loaded.isOk());
  CHECK(loaded.value().metallicRoughnessMap == assetKey(packed));
  record.artifactSchema = kMaterialArtifactSchemaVersion;
  CHECK(loadMaterialAsset(artifactPath, metadataPath, &record).isErr());

  writeFile(metadataPath, oldMetadata);
  CHECK(loadMaterialAsset(artifactPath, metadataPath).isErr());
  writeFile(artifactPath, oldArtifact);
  writeFile(metadataPath, newMetadata);
  CHECK(loadMaterialAsset(artifactPath, metadataPath).isErr());
  recipe.metallicRoughnessMapAsset.reset();
  cook(serializeMaterialSource(recipe));
  CHECK(readFile(artifactPath) == oldArtifact);
  CHECK(readFile(metadataPath) == oldMetadata);
}
TEST_CASE("occlusion material versions match the binding and catalog", "[asset_system][material]") {
  TempDirGuard dir("occlusion_versions");
  const auto sourcePath = dir.path / "surface.material.txt";
  const auto artifactPath = dir.path / "surface.amaterial";
  const auto metadataPath = dir.path / "surface.amaterial.meta.txt";
  const auto guid = testAssetGuid("surface");
  const auto occlusion = testAssetGuid("occlusion");
  auto recipe = parseMaterialSource(kValidPbrSource).value();
  const auto unbound = serializeMaterialSource(recipe);
  auto cook = [&](std::string_view source) {
    writeFile(sourcePath, std::string(source));
    REQUIRE(cookMaterial(sourcePath.string(), "surface.material.txt", guid, artifactPath.string(),
                         metadataPath.string()).isOk());
  };
  cook(unbound);
  const auto oldArtifact = readFile(artifactPath);
  const auto oldMetadata = readFile(metadataPath);
  CHECK(oldArtifact.size() == kMaterialArtifactHeaderSizeBytes);
  CHECK(oldMetadata.starts_with("atlantis_material_metadata_version: 9"));
  recipe.occlusionMapAsset = occlusion;
  const auto bound = serializeMaterialSource(recipe);
  CHECK(bound.starts_with("atlantis_material_source_version: 12"));
  CHECK(bound.ends_with("occlusion_map_asset: " + toString(occlusion) + "\n"));
  CHECK(parseMaterialSource(bound).value().occlusionMapAsset == occlusion);
  CHECK(parseMaterialSource(bound + "roughness_factor: 1\n").isErr());

  CHECK(parseMaterialSource(bound + "normal_map_asset: " + toString(testAssetGuid("normal")) + "\n").isErr());
  cook(bound);
  const auto newArtifact = readFile(artifactPath);
  const auto newMetadata = readFile(metadataPath);
  CHECK(newArtifact.size() == oldArtifact.size() + sizeof(AssetId));
  CHECK(newMetadata.starts_with("atlantis_material_metadata_version: 11"));
  CHECK(newMetadata.find("occlusion_map_asset_id: ") != std::string::npos);
  AssetCatalogRecord record;
  record.guid = guid;
  record.assetId = assetKey(guid);
  record.type = CatalogAssetType::Material;
  record.artifactSchema = kOcclusionMaterialArtifactSchemaVersion;
  const auto loaded = loadMaterialAsset(artifactPath, metadataPath, &record);
  REQUIRE(loaded.isOk());
  CHECK(loaded.value().occlusionMap == assetKey(occlusion));
  record.artifactSchema = kMaterialArtifactSchemaVersion;
  CHECK(loadMaterialAsset(artifactPath, metadataPath, &record).isErr());

  writeFile(metadataPath, oldMetadata);
  CHECK(loadMaterialAsset(artifactPath, metadataPath).isErr());
  writeFile(artifactPath, oldArtifact);
  writeFile(metadataPath, newMetadata);
  CHECK(loadMaterialAsset(artifactPath, metadataPath).isErr());
  recipe.occlusionMapAsset.reset();
  cook(serializeMaterialSource(recipe));
  CHECK(readFile(artifactPath) == oldArtifact);
  CHECK(readFile(metadataPath) == oldMetadata);
}

TEST_CASE("Spec 0288: cookMaterial handles Mask on v11..v13 and mapped-mirrored v15/v14",
          "[asset_system][material][spec0288]") {
  TempDirGuard dir("spec0288_cook");
  const auto guid = testAssetGuid("foliage");
  const auto normal = testAssetGuid("normal");
  const auto arm = testAssetGuid("arm");
  auto recipe = parseMaterialSource(kValidPbrSource).value();
  recipe.alphaMode = MaterialAlphaMode::Mask;
  recipe.alphaCutoff = 0.35f;
  recipe.normalMapAsset = normal;
  recipe.metallicRoughnessMapAsset = arm;
  recipe.occlusionMapAsset = arm;

  const auto sourcePath = dir.path / "foliage.material.txt";
  const auto artifactPath = dir.path / "foliage.amaterial";
  const auto metadataPath = dir.path / "foliage.amaterial.meta.txt";

  // v13 with Mask + shared ARM.
  writeFile(sourcePath, serializeMaterialSource(recipe));
  REQUIRE(cookMaterial(sourcePath.string(), "foliage.material.txt", guid, artifactPath.string(),
                       metadataPath.string()).isOk());
  const auto v13Loaded = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(v13Loaded.isOk());
  CHECK(v13Loaded.value().alphaMode == MaterialAlphaMode::Mask);
  CHECK(v13Loaded.value().alphaCutoff == 0.35f);
  CHECK(v13Loaded.value().metallicRoughnessMap == assetKey(arm));
  CHECK(v13Loaded.value().occlusionMap == assetKey(arm));
  CHECK(v13Loaded.value().mirrorBackfaceNormal == MirrorBackfaceSwitch::Off);

  // v15/v14 with Mask + normal + shared ARM + mirrorBackfaceNormal.
  recipe.mirrorBackfaceNormal = true;
  writeFile(sourcePath, serializeMaterialSource(recipe));
  REQUIRE(cookMaterial(sourcePath.string(), "foliage.material.txt", guid, artifactPath.string(),
                       metadataPath.string()).isOk());
  CHECK(readFile(artifactPath).size() == 144);
  const auto v15Loaded = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(v15Loaded.isOk());
  CHECK(v15Loaded.value().mirrorBackfaceNormal == MirrorBackfaceSwitch::On);
  CHECK(v15Loaded.value().metallicRoughnessMap == assetKey(arm));
  CHECK(v15Loaded.value().occlusionMap == assetKey(arm));
}
