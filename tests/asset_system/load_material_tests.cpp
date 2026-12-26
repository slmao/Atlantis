#include <atlantis/asset_system/load_material.h>

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/cook_material.h>
#include <atlantis/asset_system/load.h>
#include <atlantis/asset_system/material_artifact.h>
#include <atlantis/asset_system/material_source.h>
#include <atlantis/asset_system/material_metadata.h>

#include <catch2/catch_test_macros.hpp>

#include <atomic>
#include <charconv>
#include <filesystem>
#include <fstream>
#include <initializer_list>
#include <iterator>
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
      : path(fs::temp_directory_path() / "atlantis_asset_system_load_material_tests" /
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

constexpr std::string_view kValidSource =
    "atlantis_material_source_version: 10\n"
    "kind: unlit_textured\n"
    "texture: 2b1e4c4d-54ac-814e-bbd5-68707192b012\n"
    "filter: linear\n"
    "address_mode: repeat\n";

[[nodiscard]] std::pair<fs::path, fs::path> cookValidMaterial(const fs::path& dir) {
  const fs::path sourcePath = dir / "unlit_textured_quad.material.txt";
  writeFile(sourcePath, std::string(kValidSource));

  const fs::path artifactPath = dir / "unlit_textured_quad.amaterial";
  const fs::path metadataPath = dir / "unlit_textured_quad.amaterial.meta.txt";
  const auto result = cookMaterial(sourcePath.string(), "materials/unlit_textured_quad.material.txt",
                                    testAssetGuid("materials/unlit_textured_quad.material.txt"),
                                    artifactPath.string(), metadataPath.string());
  REQUIRE(result.isOk());
  return {artifactPath, metadataPath};
}

}  // namespace

TEST_CASE("loadMaterialAsset loads a well-formed artifact/metadata pair", "[asset_system][material]") {
  TempDirGuard dir("success");
  const auto [artifactPath, metadataPath] = cookValidMaterial(dir.path);

  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isOk());
  CHECK(result.value().kind == MaterialKind::UnlitTextured);
  CHECK(result.value().textureAsset == assetKey(testAssetGuid("textures/textured_quad_source_unorm.png")));
  CHECK(result.value().filter == MaterialSamplerFilter::Linear);
  CHECK(result.value().addressMode == MaterialSamplerAddressMode::Repeat);
  CHECK(result.value().baseColorFactor[0] == 1.0f);
  CHECK(result.value().metallicFactor == 1.0f);
  CHECK(result.value().roughnessFactor == 1.0f);
}

TEST_CASE("preview material loads bounded bytes against its catalog identity", "[asset_system][material][preview-pair]") {
  TempDirGuard dir("preview");
  const auto [artifactPath, metadataPath] = cookValidMaterial(dir.path);
  const auto guid = testAssetGuid("materials/unlit_textured_quad.material.txt");
  AssetCatalogRecord record;
  record.type = CatalogAssetType::Material;
  record.guid = guid;
  record.assetId = assetKey(guid);
  record.artifactSchema = kMaterialArtifactSchemaVersion;
  record.artifact = artifactPath.generic_string();
  record.metadata = metadataPath.generic_string();

  REQUIRE(loadPreviewMaterialAsset(record).isOk());
  SECTION("valid sidecar from another catalog identity is invalid") {
    record.guid = testAssetGuid("other material");
    record.assetId = assetKey(record.guid);
    CHECK(loadPreviewMaterialAsset(record).error() == PreviewArtifactLoadError::Invalid);
  }
  SECTION("valid artifact from another catalog schema is invalid") {
    ++record.artifactSchema;
    CHECK(loadPreviewMaterialAsset(record).error() == PreviewArtifactLoadError::Invalid);
  }
  SECTION("oversized artifact is rejected before decode") {
    fs::resize_file(artifactPath, kPreviewMaterialMaxArtifactBytes);
    CHECK(loadPreviewMaterialAsset(record).error() == PreviewArtifactLoadError::Invalid);
    fs::resize_file(artifactPath, kPreviewMaterialMaxArtifactBytes + 1);
    CHECK(loadPreviewMaterialAsset(record).error() == PreviewArtifactLoadError::TooLarge);
  }
  SECTION("oversized sidecar is rejected before parse") {
    fs::resize_file(metadataPath, kPreviewMeshMaxMetadataBytes + 1);
    CHECK(loadPreviewMaterialAsset(record).error() == PreviewArtifactLoadError::TooLarge);
  }
}

TEST_CASE("loadMaterialAsset loads a well-formed PbrDirectLit material with its own PBR parameters",
          "[asset_system][material]") {
  TempDirGuard dir("pbr_success");
  const fs::path sourcePath = dir.path / "pbr_dielectric_rough.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: pbr_direct_lit\n"
            "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 0.8 0.2 0.1 1.0\n"
            "metallic_factor: 0.5\n"
            "roughness_factor: 0.25\n");
  const fs::path artifactPath = dir.path / "pbr_dielectric_rough.amaterial";
  const fs::path metadataPath = dir.path / "pbr_dielectric_rough.amaterial.meta.txt";
  const auto cookResult = cookMaterial(sourcePath.string(), "materials/pbr_dielectric_rough.material.txt",
                                        testAssetGuid("materials/pbr_dielectric_rough.material.txt"),
                                        artifactPath.string(), metadataPath.string());
  REQUIRE(cookResult.isOk());

  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isOk());
  CHECK(result.value().kind == MaterialKind::PbrDirectLit);
  CHECK(result.value().baseColorFactor[0] == 0.8f);
  CHECK(result.value().baseColorFactor[1] == 0.2f);
  CHECK(result.value().baseColorFactor[2] == 0.1f);
  CHECK(result.value().baseColorFactor[3] == 1.0f);
  CHECK(result.value().metallicFactor == 0.5f);
  CHECK(result.value().roughnessFactor == 0.25f);
}

// Real, disclosed regression coverage (found during Plan 0023's own
// final review): a non-"round" float value (one std::to_string(float)'s
// fixed 6-decimal-place formatting does NOT round-trip exactly, unlike
// every other value this test file's own literals happen to use) --
// this would have failed with MetadataArtifactMismatch against
// serializeMaterialMetadata()'s own former std::to_string()-based
// formatting (metadata.cpp's own text round-trip loses precision;
// load_material.cpp's own exact-equality artifact-vs-metadata check
// then spuriously rejects a legitimately, self-consistently cooked
// material), proving the fix (std::to_chars(), a shortest-round-trip
// guarantee) is real, not merely decorative.
TEST_CASE("loadMaterialAsset round-trips a metallic_factor value that std::to_string(float) would NOT preserve "
          "through the metadata sidecar's own text encoding",
          "[asset_system][material]") {
  TempDirGuard dir("pbr_precise_float_roundtrip");
  const fs::path sourcePath = dir.path / "pbr_precise.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: pbr_direct_lit\n"
            "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1.0 1.0 1.0 1.0\n"
            "metallic_factor: 0.123456789\n"
            "roughness_factor: 0.333333333\n");
  const fs::path artifactPath = dir.path / "pbr_precise.amaterial";
  const fs::path metadataPath = dir.path / "pbr_precise.amaterial.meta.txt";
  const auto cookResult = cookMaterial(sourcePath.string(), "materials/pbr_precise.material.txt",
                                        testAssetGuid("materials/pbr_precise.material.txt"),
                                        artifactPath.string(), metadataPath.string());
  REQUIRE(cookResult.isOk());

  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isOk());
  // The exact float32 nearest to the source text's own decimal literal
  // -- confirms the metadata sidecar's own round-trip preserved the
  // precise bit pattern, not merely "close enough".
  float expectedMetallic = 0.0f;
  const std::string_view metallicText = "0.123456789";
  std::from_chars(metallicText.data(), metallicText.data() + metallicText.size(), expectedMetallic);
  float expectedRoughness = 0.0f;
  const std::string_view roughnessText = "0.333333333";
  std::from_chars(roughnessText.data(), roughnessText.data() + roughnessText.size(), expectedRoughness);
  CHECK(result.value().metallicFactor == expectedMetallic);
  CHECK(result.value().roughnessFactor == expectedRoughness);
}

TEST_CASE("loadMaterialAsset detects a metadata/artifact mismatch scoped to metallicFactor alone",
          "[asset_system][material]") {
  TempDirGuard dir("metallic_mismatch");
  const fs::path sourcePath = dir.path / "pbr.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: pbr_direct_lit\n"
            "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1.0 1.0 1.0 1.0\n"
            "metallic_factor: 0.5\n"
            "roughness_factor: 0.25\n");
  const fs::path artifactPath = dir.path / "pbr.amaterial";
  const fs::path metadataPath = dir.path / "pbr.amaterial.meta.txt";
  const auto cookResult = cookMaterial(sourcePath.string(), "materials/pbr.material.txt", testAssetGuid("materials/pbr.material.txt"), artifactPath.string(),
                                        metadataPath.string());
  REQUIRE(cookResult.isOk());

  std::string metadataText;
  {
    std::ifstream in(metadataPath, std::ios::binary);
    std::ostringstream buffer;
    buffer << in.rdbuf();
    metadataText = buffer.str();
  }
  // Plan 0023's own final review: serializeMaterialMetadata() now formats
  // via formatFloat() (std::to_chars, shortest round-trip), not the former
  // std::to_string()'s fixed 6-decimal-place output -- "0.5", not
  // "0.500000". These literals follow that real, current serialized text.
  const std::string oldLine = "metallic_factor: 0.5";
  const std::string newLine = "metallic_factor: 0.75";
  const auto pos = metadataText.find(oldLine);
  REQUIRE(pos != std::string::npos);
  metadataText.replace(pos, oldLine.size(), newLine);
  writeFile(metadataPath, metadataText);

  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::MetadataArtifactMismatch);
}

TEST_CASE("loadMaterialAsset fails when the artifact file does not exist", "[asset_system][material]") {
  TempDirGuard dir("missing_artifact");
  const auto [artifactPath, metadataPath] = cookValidMaterial(dir.path);

  const auto result = loadMaterialAsset(dir.path / "does_not_exist.amaterial", metadataPath);
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::ArtifactFileUnreadable);
}

TEST_CASE("loadMaterialAsset fails when the metadata file does not exist", "[asset_system][material]") {
  TempDirGuard dir("missing_metadata");
  const auto [artifactPath, metadataPath] = cookValidMaterial(dir.path);

  const auto result = loadMaterialAsset(artifactPath, dir.path / "does_not_exist.meta.txt");
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::MetadataFileUnreadable);
}

TEST_CASE("loadMaterialAsset fails when the artifact fails to decode", "[asset_system][material]") {
  TempDirGuard dir("bad_artifact");
  const auto [artifactPath, metadataPath] = cookValidMaterial(dir.path);

  writeFile(artifactPath, "not a valid artifact");

  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::ArtifactDecodeFailed);
}

TEST_CASE("loadMaterialAsset fails when the metadata fails to parse", "[asset_system][material]") {
  TempDirGuard dir("bad_metadata");
  const auto [artifactPath, metadataPath] = cookValidMaterial(dir.path);

  writeFile(metadataPath, "not valid metadata\n");

  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::MetadataParseFailed);
}

TEST_CASE("loadMaterialAsset detects a deliberate artifact/metadata mismatch", "[asset_system][material]") {
  TempDirGuard dir("mismatch");
  const auto [artifactPath, metadataPath] = cookValidMaterial(dir.path);

  // Cook a second, different-texture material and swap in its metadata
  // -- same valid format on both sides, but the recorded texture_asset
  // now disagrees with the artifact's own decoded texture_asset_id.
  const fs::path otherSourcePath = dir.path / "other.material.txt";
  writeFile(otherSourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: unlit_textured\n"
            "texture: 82f7d17f-a20c-8482-afc8-08a46da4c0b1\n"
            "filter: linear\n"
            "address_mode: repeat\n");
  const fs::path otherArtifactPath = dir.path / "other.amaterial";
  const fs::path otherMetadataPath = dir.path / "other.amaterial.meta.txt";
  const auto otherResult = cookMaterial(otherSourcePath.string(), "materials/other.material.txt",
                                         testAssetGuid("materials/other.material.txt"),
                                         otherArtifactPath.string(), otherMetadataPath.string());
  REQUIRE(otherResult.isOk());

  fs::copy_file(otherMetadataPath, metadataPath, fs::copy_options::overwrite_existing);

  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::MetadataArtifactMismatch);
}

TEST_CASE(
    "loadMaterialAsset detects a metadata file whose asset_id is not the key of its asset_guid, even when "
    "kind/texture_asset still match the artifact",
    "[asset_system][material]") {
  TempDirGuard dir("self_inconsistent_metadata");
  const auto [artifactPath, metadataPath] = cookValidMaterial(dir.path);

  std::string metadataText;
  {
    std::ifstream in(metadataPath, std::ios::binary);
    std::ostringstream buffer;
    buffer << in.rdbuf();
    metadataText = buffer.str();
  }

  // Plan 0047 P8 (ADR-0097 D2/D3): the source path is provenance only, so a
  // different one still loads...
  const std::string oldLine = "source_logical_path: materials/unlit_textured_quad.material.txt";
  const std::string newLine = "source_logical_path: materials/some_other_material.material.txt";
  const auto pathPos = metadataText.find(oldLine);
  REQUIRE(pathPos != std::string::npos);
  metadataText.replace(pathPos, oldLine.size(), newLine);
  writeFile(metadataPath, metadataText);
  CHECK(loadMaterialAsset(artifactPath, metadataPath).isOk());

  // ...but an asset_id that is not the key of the recorded asset_guid is an
  // internal contradiction the artifact-vs-metadata check alone cannot see.
  const std::string guidPrefix = "asset_guid: ";
  const auto guidPos = metadataText.find(guidPrefix);
  REQUIRE(guidPos != std::string::npos);
  metadataText.replace(guidPos + guidPrefix.size(), 36, "fedcba98-7654-4321-8fed-cba987654321");
  writeFile(metadataPath, metadataText);

  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::MetadataArtifactMismatch);
}

// ---------------------------------------------------------------------------
// Plan 0041 Milestone 1: emissive_factor survives load, and the
// metadata/artifact agreement check covers it.
// ---------------------------------------------------------------------------

namespace {

[[nodiscard]] std::pair<fs::path, fs::path> cookEmissiveMaterial(const fs::path& dir) {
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
            "emissive_factor: 8 0.13 0.13\n");
  const fs::path artifactPath = dir / "emissive.amaterial";
  const fs::path metadataPath = dir / "emissive.amaterial.meta.txt";
  REQUIRE(cookMaterial(sourcePath.string(), "materials/emissive.material.txt", testAssetGuid("materials/emissive.material.txt"), artifactPath.string(),
                       metadataPath.string())
              .isOk());
  return {artifactPath, metadataPath};
}

}  // namespace

TEST_CASE("loadMaterialAsset carries emissive_factor into MaterialAssetData", "[asset_system][material][emissive]") {
  TempDirGuard dir("emissive_load");
  const auto [artifactPath, metadataPath] = cookEmissiveMaterial(dir.path);
  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isOk());
  CHECK(result.value().emissiveFactor[0] == 8.0f);
  CHECK(result.value().emissiveFactor[1] == 0.13f);
  CHECK(result.value().emissiveFactor[2] == 0.13f);
}

TEST_CASE("loadMaterialAsset detects a metadata/artifact mismatch scoped to emissiveFactor alone",
          "[asset_system][material][emissive]") {
  TempDirGuard dir("emissive_mismatch");
  const auto [artifactPath, metadataPath] = cookEmissiveMaterial(dir.path);
  std::string metadataText;
  {
    std::ifstream in(metadataPath, std::ios::binary);
    std::ostringstream buffer;
    buffer << in.rdbuf();
    metadataText = buffer.str();
  }
  const std::string oldLine = "emissive_factor: 8 0.13 0.13";
  const auto pos = metadataText.find(oldLine);
  REQUIRE(pos != std::string::npos);
  metadataText.replace(pos, oldLine.size(), "emissive_factor: 9 0.13 0.13");
  writeFile(metadataPath, metadataText);

  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::MetadataArtifactMismatch);
}

// ---------------------------------------------------------------------------
// Plan 0042 Milestone 1: alpha_mode/alpha_cutoff survive load, and the
// metadata/artifact agreement check covers each.
// ---------------------------------------------------------------------------

namespace {

[[nodiscard]] std::pair<fs::path, fs::path> cookMaskedMaterial(const fs::path& dir) {
  const fs::path sourcePath = dir / "masked.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: pbr_direct_lit\n"
            "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1.0 1.0 1.0 1.0\n"
            "metallic_factor: 0.0\n"
            "roughness_factor: 0.5\n"
            "alpha_mode: mask\n"
            "alpha_cutoff: 0.25\n");
  const fs::path artifactPath = dir / "masked.amaterial";
  const fs::path metadataPath = dir / "masked.amaterial.meta.txt";
  REQUIRE(cookMaterial(sourcePath.string(), "materials/masked.material.txt", testAssetGuid("materials/masked.material.txt"), artifactPath.string(),
                       metadataPath.string())
              .isOk());
  return {artifactPath, metadataPath};
}

void replaceMetadataLine(const fs::path& metadataPath, const std::string& oldLine, const std::string& newLine) {
  std::string metadataText;
  {
    std::ifstream in(metadataPath, std::ios::binary);
    std::ostringstream buffer;
    buffer << in.rdbuf();
    metadataText = buffer.str();
  }
  const auto pos = metadataText.find(oldLine);
  REQUIRE(pos != std::string::npos);
  metadataText.replace(pos, oldLine.size(), newLine);
  writeFile(metadataPath, metadataText);
}

}  // namespace

TEST_CASE("loadMaterialAsset carries alpha_mode and alpha_cutoff into MaterialAssetData",
          "[asset_system][material][transparency]") {
  TempDirGuard dir("alpha_load");
  const auto [artifactPath, metadataPath] = cookMaskedMaterial(dir.path);
  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isOk());
  CHECK(result.value().alphaMode == MaterialAlphaMode::Mask);
  CHECK(result.value().alphaCutoff == 0.25f);
}

TEST_CASE("loadMaterialAsset detects a metadata/artifact mismatch scoped to alphaMode alone",
          "[asset_system][material][transparency]") {
  TempDirGuard dir("alpha_mode_mismatch");
  const auto [artifactPath, metadataPath] = cookMaskedMaterial(dir.path);
  replaceMetadataLine(metadataPath, "alpha_mode: mask", "alpha_mode: blend");
  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::MetadataArtifactMismatch);
}

TEST_CASE("loadMaterialAsset detects a metadata/artifact mismatch scoped to alphaCutoff alone",
          "[asset_system][material][transparency]") {
  TempDirGuard dir("alpha_cutoff_mismatch");
  const auto [artifactPath, metadataPath] = cookMaskedMaterial(dir.path);
  replaceMetadataLine(metadataPath, "alpha_cutoff: 0.25", "alpha_cutoff: 0.5");
  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::MetadataArtifactMismatch);
}

// ---------------------------------------------------------------------------
// Plan 0046 Milestone 1 (ADR-0096): emissiveTexture survives load, and the
// metadata/artifact agreement check covers it.
// ---------------------------------------------------------------------------

namespace {

[[nodiscard]] std::pair<fs::path, fs::path> cookEmissiveTexturedMaterial(const fs::path& dir) {
  const fs::path sourcePath = dir / "glow.material.txt";
  writeFile(sourcePath,
            "atlantis_material_source_version: 10\n"
            "kind: pbr_direct_lit\n"
            "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1.0 1.0 1.0 1.0\n"
            "metallic_factor: 0.0\n"
            "roughness_factor: 0.5\n"
            "emissive_factor: 100 100 100\n"
            "emissive_texture: 09233e04-fe3c-8d67-bee7-46e2e823b0cc\n");
  const fs::path artifactPath = dir / "glow.amaterial";
  const fs::path metadataPath = dir / "glow.amaterial.meta.txt";
  REQUIRE(cookMaterial(sourcePath.string(), "materials/glow.material.txt", testAssetGuid("materials/glow.material.txt"), artifactPath.string(),
                       metadataPath.string())
              .isOk());
  return {artifactPath, metadataPath};
}

}  // namespace

TEST_CASE("loadMaterialAsset carries emissive_texture into MaterialAssetData", "[asset_system][material][emissive]") {
  TempDirGuard dir("emissive_texture_load");
  const auto [artifactPath, metadataPath] = cookEmissiveTexturedMaterial(dir.path);
  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isOk());
  CHECK(result.value().emissiveTexture == assetKey(testAssetGuid("textures/glow.dds")));
  CHECK(result.value().emissiveFactor[0] == 100.0f);
}

TEST_CASE("loadMaterialAsset detects a metadata/artifact mismatch scoped to emissiveTexture alone",
          "[asset_system][material][emissive]") {
  TempDirGuard dir("emissive_texture_mismatch_value");
  const auto [artifactPath, metadataPath] = cookEmissiveTexturedMaterial(dir.path);
  const std::string idHex = [] {
    static const char* digits = "0123456789abcdef";
    std::string hex(16, '0');
    AssetId id = assetKey(testAssetGuid("textures/glow.dds"));
    for (int i = 15; i >= 0; --i) {
      hex[static_cast<std::size_t>(i)] = digits[id & 0xF];
      id >>= 4;
    }
    return hex;
  }();
  replaceMetadataLine(metadataPath, "emissive_texture: " + idHex, "emissive_texture: 0000000000000000");
  const auto result = loadMaterialAsset(artifactPath, metadataPath);
  REQUIRE(result.isErr());
  CHECK(result.error() == MaterialLoadError::MetadataArtifactMismatch);
}

TEST_CASE("mirrored Mask material is explicit across source, artifact, metadata and catalog", "[asset_system][material]") {
  TempDirGuard dir("mirror");
  const auto guid = testAssetGuid("materials/leaf.material.txt");
  const auto source = dir.path / "leaf.material.txt";
  constexpr std::string_view flag = "backface_normal: mirror\n";
  const std::string body =
      "kind: pbr_direct_lit\n"
      "texture: 9e3d77dd-44f3-8b46-94ba-8c4670ff345f\n"
      "filter: linear\naddress_mode: repeat\nbase_color_factor: 1 1 1 1\n"
      "metallic_factor: 0\nroughness_factor: 0.5\nalpha_mode: mask\n"
      "normal_map: 09233e04-fe3c-8d67-bee7-46e2e823b0cc\n";
  const std::string legacy = "atlantis_material_source_version: 10\n" + body;
  const std::string enabled = "atlantis_material_source_version: 14\n" + body + std::string(flag);
  auto parsed = parseMaterialSource(enabled);
  REQUIRE(parsed.isOk());
  CHECK(serializeMaterialSource(parsed.value()) == enabled);
  parsed.value().mirrorBackfaceNormal = false;
  CHECK(serializeMaterialSource(parsed.value()) == legacy);
  CHECK(parseMaterialSource(legacy + std::string(flag)).isErr());
  CHECK(parseMaterialSource(enabled + std::string(flag)).isErr());
  CHECK(parseMaterialSource(enabled.substr(0, enabled.size() - flag.size())).isErr());
  for (const auto& [from, to] : std::initializer_list<std::pair<std::string, std::string>>{
           {"mirror", "on"}, {"mask", "blend"}, {"pbr_direct_lit", "pbr_sheen"},
           {"normal_map: 09233e04-fe3c-8d67-bee7-46e2e823b0cc\n", ""},
           {"mirror\n", "mirror\nocclusion_map: 09233e04-fe3c-8d67-bee7-46e2e823b0cc\n"}}) {
    auto invalid = enabled;
    invalid.replace(invalid.find(from), from.size(), to);
    CHECK(parseMaterialSource(invalid).isErr());
  }

  const auto artifact = dir.path / "mirror.amaterial";
  const auto meta = dir.path / "mirror.meta.txt";
  const auto original = dir.path / "legacy.amaterial";
  const auto oldMeta = dir.path / "legacy.meta.txt";
  writeFile(source, legacy);
  REQUIRE(cookMaterial(source.string(), "materials/leaf.material.txt", guid, original.string(), oldMeta.string()).isOk());
  writeFile(source, enabled);
  REQUIRE(cookMaterial(source.string(), "materials/leaf.material.txt", guid, artifact.string(), meta.string()).isOk());
  auto read = [](const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    return std::string(std::istreambuf_iterator<char>(in), {});
  };
  auto bytes = read(original);
  REQUIRE(bytes.size() == 124);
  bytes[8] = 13;
  bytes.append("\1\0\0\0", 4);
  REQUIRE(read(artifact) == bytes);
  auto sidecar = parseMaterialMetadata(read(meta));
  REQUIRE(sidecar.isOk());
  CHECK(serializeMaterialMetadata(sidecar.value()) == read(meta));
  CHECK(parseMaterialMetadata(read(meta) + std::string(flag)).isErr());
  CHECK(parseMaterialMetadata(read(oldMeta) + std::string(flag)).isErr());
  AssetCatalogRecord expected{};
  expected.guid = guid;
  expected.assetId = assetKey(guid);
  expected.type = CatalogAssetType::Material;
  expected.sourceSchema = 14;
  expected.artifactSchema = 13;
  const auto loaded = loadMaterialAsset(artifact, meta, &expected);
  REQUIRE(loaded.isOk());
  CHECK(loaded.value().mirrorBackfaceNormal == MirrorBackfaceSwitch::On);
  CHECK(loadMaterialAsset(artifact, oldMeta).isErr());
  CHECK(loadMaterialAsset(original, meta).isErr());
  expected.sourceSchema = 10;
  CHECK(loadMaterialAsset(artifact, meta, &expected).isErr());
  expected.artifactSchema = 9;
  REQUIRE(loadMaterialAsset(original, oldMeta, &expected).isOk());
  expected.sourceSchema = 14;
  CHECK(loadMaterialAsset(original, oldMeta, &expected).isErr());
  for (auto bad : {bytes.substr(0, 127), bytes + "x", std::string(bytes).replace(124, 1, 1, '\0'),
                   std::string(bytes).replace(127, 1, 1, '\1'), std::string(bytes).replace(108, 4, 4, '\0'),
                   std::string(bytes).replace(56, 8, 8, '\0')}) {
    writeFile(artifact, bad);
    const auto rejected = loadMaterialAsset(artifact, meta);
    REQUIRE(rejected.isErr());
    CHECK(rejected.error() == MaterialLoadError::ArtifactDecodeFailed);
  }
}

TEST_CASE("Spec 0288: mapped mirrored Mask material uses exact 144-byte artifact v14, metadata v14, and catalog 15/14",
          "[asset_system][material][spec0288]") {
  TempDirGuard dir("mapped_mirror");
  const auto guid = testAssetGuid("materials/fern.material.txt");
  const auto base = testAssetGuid("textures/fern_diff.png");
  const auto normal = testAssetGuid("textures/fern_nor.png");
  const auto arm = testAssetGuid("textures/fern_arm.png");

  ParsedMaterialSource recipe;
  recipe.kind = MaterialKind::PbrDirectLit;
  recipe.textureAsset = base;
  recipe.filter = MaterialSamplerFilter::Linear;
  recipe.addressMode = MaterialSamplerAddressMode::Repeat;
  recipe.metallicFactor = 0.0f;
  recipe.roughnessFactor = 1.0f;
  recipe.alphaMode = MaterialAlphaMode::Mask;
  recipe.alphaCutoff = 0.45f;
  recipe.normalMapAsset = normal;
  recipe.metallicRoughnessMapAsset = arm;
  recipe.occlusionMapAsset = arm;
  recipe.mirrorBackfaceNormal = true;

  const std::string text = serializeMaterialSource(recipe);
  REQUIRE(text.starts_with("atlantis_material_source_version: 15\n"));

  const auto source = dir.path / "fern.material.txt";
  const auto artifact = dir.path / "fern.amaterial";
  const auto meta = dir.path / "fern.meta.txt";
  writeFile(source, text);
  REQUIRE(cookMaterial(source.string(), "materials/fern.material.txt", guid, artifact.string(), meta.string()).isOk());

  std::ifstream in(artifact, std::ios::binary);
  const std::string bytes(std::istreambuf_iterator<char>(in), {});
  REQUIRE(bytes.size() == 144);
  CHECK(static_cast<unsigned char>(bytes[8]) == kMappedMirrorMaterialArtifactSchemaVersion);
  CHECK(static_cast<unsigned char>(bytes[140]) == 1);

  std::ifstream metaIn(meta, std::ios::binary);
  const std::string metaText(std::istreambuf_iterator<char>(metaIn), {});
  CHECK(metaText.starts_with("atlantis_material_metadata_version: 14\n"));
  const auto parsedMeta = parseMaterialMetadata(metaText);
  REQUIRE(parsedMeta.isOk());
  CHECK(serializeMaterialMetadata(parsedMeta.value()) == metaText);

  AssetCatalogRecord expected{};
  expected.guid = guid;
  expected.assetId = assetKey(guid);
  expected.type = CatalogAssetType::Material;
  expected.sourceSchema = kMappedMirrorMaterialSourceSchemaVersion;
  expected.artifactSchema = kMappedMirrorMaterialArtifactSchemaVersion;
  const auto loaded = loadMaterialAsset(artifact, meta, &expected);
  REQUIRE(loaded.isOk());
  CHECK(loaded.value().alphaMode == MaterialAlphaMode::Mask);
  CHECK(loaded.value().alphaCutoff == 0.45f);
  CHECK(loaded.value().metallicRoughnessMap == assetKey(arm));
  CHECK(loaded.value().occlusionMap == assetKey(arm));
  CHECK(loaded.value().mirrorBackfaceNormal == MirrorBackfaceSwitch::On);

  // Mismatched catalog sourceSchema (v14 instead of v15) must fail closed.
  expected.sourceSchema = kMirrorMaterialSourceSchemaVersion;
  CHECK(loadMaterialAsset(artifact, meta, &expected).isErr());

  // Corruptions: truncated, extra byte, mirror flag != 1, both maps zeroed.
  for (auto bad : {bytes.substr(0, 143), bytes + "x", std::string(bytes).replace(140, 1, 1, '\0'),
                   std::string(bytes).replace(124, 16, 16, '\0')}) {
    writeFile(artifact, bad);
    const auto rejected = loadMaterialAsset(artifact, meta);
    REQUIRE(rejected.isErr());
    CHECK(rejected.error() == MaterialLoadError::ArtifactDecodeFailed);
  }
}

TEST_CASE("Spec 0313: pbr_terrain_splat uses source v16, 188-byte artifact v15, metadata v15, and catalog 16/15",
          "[asset_system][material][spec0313]") {
  TempDirGuard dir("terrain_splat");
  const auto guid = testAssetGuid("materials/valley_terrain.material.txt");
  const auto splatWeight = testAssetGuid("textures/valley_splat.png");
  const auto macroTint = testAssetGuid("textures/valley_macro.png");
  const auto albedoHeight = testAssetGuid("textures/terrain_albedo_height_atlas.png");
  const auto normalAtlas = testAssetGuid("textures/terrain_normal_atlas.png");
  const auto armAtlas = testAssetGuid("textures/terrain_arm_atlas.png");

  ParsedMaterialSource recipe;
  recipe.kind = MaterialKind::PbrTerrainSplat;
  recipe.textureAsset = splatWeight;
  recipe.filter = MaterialSamplerFilter::Linear;
  recipe.addressMode = MaterialSamplerAddressMode::ClampToEdge;
  recipe.baseColorFactor[0] = 0.95f;
  recipe.baseColorFactor[1] = 0.98f;
  recipe.baseColorFactor[2] = 0.96f;
  recipe.baseColorFactor[3] = 1.0f;
  recipe.metallicFactor = 0.0f;
  recipe.roughnessFactor = 1.0f;
  recipe.macroTintMapAsset = macroTint;
  recipe.layerAlbedoHeightAtlasAsset = albedoHeight;
  recipe.layerNormalAtlasAsset = normalAtlas;
  recipe.layerArmAtlasAsset = armAtlas;
  recipe.layerTiling[0] = 0.18f;
  recipe.layerTiling[1] = 0.14f;
  recipe.layerTiling[2] = 0.35f;
  recipe.layerTiling[3] = 0.22f;
  recipe.heightContrast = 0.18f;
  recipe.macroStrength = 0.90f;
  recipe.normalStrength = 1.15f;
  recipe.tilingSpace = MaterialTerrainTilingSpace::WorldXz;

  const std::string text = serializeMaterialSource(recipe);
  REQUIRE(text.starts_with("atlantis_material_source_version: 16\n"));
  const auto reparsed = parseMaterialSource(text);
  REQUIRE(reparsed.isOk());
  CHECK(serializeMaterialSource(reparsed.value()) == text);
  CHECK(reparsed.value().kind == MaterialKind::PbrTerrainSplat);
  CHECK(reparsed.value().macroTintMapAsset == macroTint);
  CHECK(reparsed.value().layerAlbedoHeightAtlasAsset == albedoHeight);
  CHECK(reparsed.value().layerNormalAtlasAsset == normalAtlas);
  CHECK(reparsed.value().layerArmAtlasAsset == armAtlas);
  CHECK(reparsed.value().layerTiling[2] == 0.35f);
  CHECK(reparsed.value().heightContrast == 0.18f);
  CHECK(reparsed.value().macroStrength == 0.90f);
  CHECK(reparsed.value().normalStrength == 1.15f);
  CHECK(reparsed.value().tilingSpace == MaterialTerrainTilingSpace::WorldXz);

  // Reject forbidden fields and non-terrain kind on v16.
  CHECK(parseMaterialSource(text + "alpha_mode: mask\n").isErr());
  CHECK(parseMaterialSource(text + "normal_map: " + toString(normalAtlas) + "\n").isErr());
  std::string wrongKind = text;
  wrongKind.replace(wrongKind.find("pbr_terrain_splat"), 17, "pbr_direct_lit");
  const auto wrongKindRes = parseMaterialSource(wrongKind);
  REQUIRE(wrongKindRes.isErr());
  CHECK(wrongKindRes.error() == MaterialSourceParseError::TerrainSplatFieldsNotSupportedForKind);

  const auto source = dir.path / "valley_terrain.material.txt";
  const auto artifact = dir.path / "valley_terrain.amaterial";
  const auto meta = dir.path / "valley_terrain.meta.txt";
  writeFile(source, text);
  REQUIRE(cookMaterial(source.string(), "materials/valley_terrain.material.txt", guid, artifact.string(), meta.string())
              .isOk());

  // Out-of-range height_contrast must be rejected at cook time.
  auto badRecipe = recipe;
  badRecipe.heightContrast = 0.0f;
  const auto badSource = dir.path / "bad_terrain.material.txt";
  writeFile(badSource, serializeMaterialSource(badRecipe));
  CHECK(cookMaterial(badSource.string(), "materials/bad_terrain.material.txt", guid, artifact.string(), meta.string())
            .isErr());

  std::ifstream in(artifact, std::ios::binary);
  const std::string bytes(std::istreambuf_iterator<char>(in), {});
  REQUIRE(bytes.size() == kTerrainSplatMaterialArtifactSizeBytes);
  CHECK(static_cast<unsigned char>(bytes[8]) == kTerrainSplatMaterialArtifactSchemaVersion);
  CHECK(static_cast<unsigned char>(bytes[12]) == 6);

  std::ifstream metaIn(meta, std::ios::binary);
  const std::string metaText(std::istreambuf_iterator<char>(metaIn), {});
  CHECK(metaText.starts_with("atlantis_material_metadata_version: 15\n"));
  const auto parsedMeta = parseMaterialMetadata(metaText);
  REQUIRE(parsedMeta.isOk());
  CHECK(serializeMaterialMetadata(parsedMeta.value()) == metaText);

  AssetCatalogRecord expected{};
  expected.guid = guid;
  expected.assetId = assetKey(guid);
  expected.type = CatalogAssetType::Material;
  expected.sourceSchema = kTerrainSplatMaterialSourceSchemaVersion;
  expected.artifactSchema = kTerrainSplatMaterialArtifactSchemaVersion;
  const auto loaded = loadMaterialAsset(artifact, meta, &expected);
  REQUIRE(loaded.isOk());
  CHECK(loaded.value().kind == MaterialKind::PbrTerrainSplat);
  CHECK(loaded.value().textureAsset == assetKey(splatWeight));
  CHECK(loaded.value().macroTintMap == assetKey(macroTint));
  CHECK(loaded.value().layerAlbedoHeightAtlas == assetKey(albedoHeight));
  CHECK(loaded.value().layerNormalAtlas == assetKey(normalAtlas));
  CHECK(loaded.value().layerArmAtlas == assetKey(armAtlas));
  CHECK(loaded.value().layerTiling[0] == 0.18f);
  CHECK(loaded.value().layerTiling[3] == 0.22f);
  CHECK(loaded.value().heightContrast == 0.18f);
  CHECK(loaded.value().macroStrength == 0.90f);
  CHECK(loaded.value().normalStrength == 1.15f);
  CHECK(loaded.value().tilingSpace == MaterialTerrainTilingSpace::WorldXz);

  // Catalog schema mismatch must fail closed.
  expected.sourceSchema = kMappedMirrorMaterialSourceSchemaVersion;
  CHECK(loadMaterialAsset(artifact, meta, &expected).isErr());

  // Artifact corruptions: truncated, extra byte, zeroed atlas id, invalid tiling space.
  for (auto bad : {bytes.substr(0, 187), bytes + "x", std::string(bytes).replace(124, 8, 8, '\0'),
                   std::string(bytes).replace(184, 1, 1, '\x02')}) {
    writeFile(artifact, bad);
    const auto rejected = loadMaterialAsset(artifact, meta);
    REQUIRE(rejected.isErr());
    CHECK(rejected.error() == MaterialLoadError::ArtifactDecodeFailed);
  }
}
