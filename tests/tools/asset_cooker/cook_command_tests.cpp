#include <cook_command.h>
#include "test_catalog_source.h"

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/load_material.h>
#include <atlantis/asset_system/material_artifact.h>
#include <atlantis/asset_system/material_source.h>

#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <atomic>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <optional>
#include <random>
#include <sstream>
#include <string>
#include <vector>

using atlantis::tools::asset_cooker::test::writeCatalogSourceCovering;
using atlantis::tools::asset_cooker::CookCommandRequest;
using atlantis::tools::asset_cooker::runCookCommand;

namespace {

namespace fs = std::filesystem;

// Per-process tag: catch_discover_tests runs each TEST_CASE in its own
// process under ctest -j, and the counter below restarts at 0 in each.
const std::string gProcessTag = std::to_string(std::random_device{}());
std::atomic<int> gScratchCounter{0};

// RAII guard so a REQUIRE failure mid-test still cleans up via stack
// unwinding, matching this project's own established TempDirGuard
// precedent (tests/image_regression/*_tests.cpp).
struct TempDirGuard {
  fs::path path;
  explicit TempDirGuard(const std::string& label)
      : path(fs::temp_directory_path() / "atlantis_asset_cooker_cmd_tests" /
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

[[nodiscard]] std::string readFileText(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  REQUIRE(in.is_open());
  std::ostringstream buffer;
  buffer << in.rdbuf();
  return buffer.str();
}

// Every entry whose name starts with the given stem and contains
// ".tmp-" -- writeBytesAtomically()'s own temp-file naming convention
// (Plan 0012 Section D10). Used to prove no temp file survives a
// failed cook.
[[nodiscard]] std::vector<fs::path> findTempFiles(const fs::path& dir, const std::string& stem) {
  std::vector<fs::path> found;
  if (!fs::exists(dir)) return found;
  for (const auto& entry : fs::directory_iterator(dir)) {
    const std::string name = entry.path().filename().string();
    if (name.find(stem) == 0 && name.find(".tmp-") != std::string::npos) found.push_back(entry.path());
  }
  return found;
}

constexpr std::string_view kValidTriangleSource =
    "atlantis_static_mesh_source_version: 3\n"
    "vertex_count: 3\n"
    "index_count: 3\n"
    "vertex: 0.0 0.0 0.0 1.0 0.0 0.0 0.0 0.0 0.577350269 0.577350269 0.577350269\n"
    "vertex: 1.0 0.0 0.0 0.0 1.0 0.0 1.0 0.0 0.577350269 0.577350269 0.577350269\n"
    "vertex: 0.0 1.0 0.0 0.0 0.0 1.0 0.0 1.0 0.577350269 0.577350269 0.577350269\n"
    "index: 0 1 2\n";

// A different, still-valid mesh, distinct from kValidTriangleSource --
// used to prove an overwrite of an existing destination actually
// replaces its content, not merely leaves the old content in place
// while silently reporting success.
constexpr std::string_view kValidSquareSource =
    "atlantis_static_mesh_source_version: 3\n"
    "vertex_count: 4\n"
    "index_count: 6\n"
    "vertex: 0.0 0.0 0.0 1.0 1.0 1.0 0.0 0.0 0.577350269 0.577350269 0.577350269\n"
    "vertex: 1.0 0.0 0.0 1.0 1.0 1.0 1.0 0.0 0.577350269 0.577350269 0.577350269\n"
    "vertex: 1.0 1.0 0.0 1.0 1.0 1.0 1.0 1.0 0.577350269 0.577350269 0.577350269\n"
    "vertex: 0.0 1.0 0.0 1.0 1.0 1.0 0.0 1.0 0.577350269 0.577350269 0.577350269\n"
    "index: 0 1 2\n"
    "index: 2 3 0\n";

}  // namespace

TEST_CASE("codec 0074 CLI reports scene capacity refusal without outputs or stamp", "[asset_cooker][codec0074]") {
  TempDirGuard dir("scene_capacity");
  const auto assetRoot = dir.path / "assets";
  const auto sourcePath = assetRoot / "oversized.scene.txt";
  const auto outputDir = dir.path / "out";
  std::ostringstream source;
  source << "atlantis_scene_source_version: 7\nnode_count: 65537\nactive_camera: none\n";
  for (unsigned i = 1; i <= 65537; ++i) {
    source << "node: node_id=" << i << " guid=00740074-0074-4074-8074-"
           << std::hex << std::setw(12) << std::setfill('0') << i << std::dec
           << " parent=none position=0 0 0 rotation=0 0 0 scale=1 1 1\n";
  }
  writeFile(sourcePath, source.str());
  CookCommandRequest request;
  request.kind = atlantis::tools::asset_cooker::AssetKind::Scene;
  request.sourcePath = sourcePath.string();
  request.assetRoot = assetRoot.string();
  request.outputDir = outputDir.string();
  request.stampPath = (dir.path / "scene.stamp").string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  std::ostringstream diagnostics;
  int exitCode = 0;
  {
    struct RestoreCerr {
      std::streambuf* previous;
      ~RestoreCerr() { std::cerr.rdbuf(previous); }
    } restore{std::cerr.rdbuf(diagnostics.rdbuf())};
    exitCode = runCookCommand(request);
  }
  CHECK(exitCode != 0);
  CHECK(diagnostics.str().find("scene node count exceeds artifact capacity") != std::string::npos);
  CHECK_FALSE(fs::exists(outputDir / "oversized.ascene"));
  CHECK_FALSE(fs::exists(outputDir / "oversized.ascene.meta.txt"));
  CHECK_FALSE(fs::exists(outputDir / "oversized.ascene.catalog.txt"));
  CHECK_FALSE(fs::exists(request.stampPath));
  CHECK(findTempFiles(outputDir, "oversized.ascene").empty());
}

TEST_CASE("runCookCommand cooks a well-formed asset and writes a stamp", "[asset_cooker]") {
  TempDirGuard dir("cook_success");
  const fs::path assetRoot = dir.path / "assets";
  const fs::path outputDir = dir.path / "out";
  writeFile(assetRoot / "meshes" / "triangle.mesh.txt", std::string(kValidTriangleSource));

  CookCommandRequest request;
  request.sourcePath = (assetRoot / "meshes" / "triangle.mesh.txt").string();
  request.assetRoot = assetRoot.string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  request.outputDir = outputDir.string();
  request.stampPath = (outputDir / "triangle.stamp").string();

  CHECK(runCookCommand(request) == 0);
  CHECK(fs::exists(outputDir / "meshes" / "triangle.amesh"));
  CHECK(fs::exists(outputDir / "meshes" / "triangle.amesh.meta.txt"));
  CHECK(fs::exists(outputDir / "triangle.stamp"));
}

TEST_CASE("runCookCommand fails when the source file does not exist", "[asset_cooker]") {
  TempDirGuard dir("cook_missing_source");
  const fs::path assetRoot = dir.path / "assets";
  fs::create_directories(assetRoot);

  CookCommandRequest request;
  request.sourcePath = (assetRoot / "meshes" / "does_not_exist.mesh.txt").string();
  request.assetRoot = assetRoot.string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  request.outputDir = (dir.path / "out").string();

  CHECK(runCookCommand(request) != 0);
}

TEST_CASE("runCookCommand fails on a malformed source", "[asset_cooker]") {
  TempDirGuard dir("cook_malformed");
  const fs::path assetRoot = dir.path / "assets";
  writeFile(assetRoot / "meshes" / "bad.mesh.txt", "not a valid mesh source\n");

  CookCommandRequest request;
  request.sourcePath = (assetRoot / "meshes" / "bad.mesh.txt").string();
  request.assetRoot = assetRoot.string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  request.outputDir = (dir.path / "out").string();

  CHECK(runCookCommand(request) != 0);
}

TEST_CASE("runCookCommand fails on a well-formed but old (pre-UV0), version-1 source", "[asset_cooker]") {
  // Plan 0017 Section D4/V11: version 1 (six-field, no UV0) is rejected
  // outright through the real CLI, no compatible/dual-version read --
  // distinct from "malformed source" above, since this input is
  // otherwise well-formed under the old grammar.
  TempDirGuard dir("cook_old_version");
  const fs::path assetRoot = dir.path / "assets";
  writeFile(assetRoot / "meshes" / "old.mesh.txt",
            "atlantis_static_mesh_source_version: 1\n"
            "vertex_count: 3\n"
            "index_count: 3\n"
            "vertex: 0.0 0.0 0.0 1.0 0.0 0.0\n"
            "vertex: 1.0 0.0 0.0 0.0 1.0 0.0\n"
            "vertex: 0.0 1.0 0.0 0.0 0.0 1.0\n"
            "index: 0 1 2\n");

  CookCommandRequest request;
  request.sourcePath = (assetRoot / "meshes" / "old.mesh.txt").string();
  request.assetRoot = assetRoot.string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  request.outputDir = (dir.path / "out").string();

  CHECK(runCookCommand(request) != 0);
  CHECK_FALSE(fs::exists(dir.path / "out" / "old.amesh"));
}

TEST_CASE("runCookCommand fails on a well-formed but old (pre-normal), version-2 source", "[asset_cooker]") {
  // Plan 0020: version 2 (eight-field, no normal) is now also rejected
  // outright through the real CLI, exactly like version 1 already was
  // -- the direct successor to the version-1 case above, now that
  // version 2 is also superseded.
  TempDirGuard dir("cook_old_v2_version");
  const fs::path assetRoot = dir.path / "assets";
  writeFile(assetRoot / "meshes" / "old_v2.mesh.txt",
            "atlantis_static_mesh_source_version: 2\n"
            "vertex_count: 3\n"
            "index_count: 3\n"
            "vertex: 0.0 0.0 0.0 1.0 0.0 0.0 0.0 0.0\n"
            "vertex: 1.0 0.0 0.0 0.0 1.0 0.0 1.0 0.0\n"
            "vertex: 0.0 1.0 0.0 0.0 0.0 1.0 0.0 1.0\n"
            "index: 0 1 2\n");

  CookCommandRequest request;
  request.sourcePath = (assetRoot / "meshes" / "old_v2.mesh.txt").string();
  request.assetRoot = assetRoot.string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  request.outputDir = (dir.path / "out").string();

  CHECK(runCookCommand(request) != 0);
  CHECK_FALSE(fs::exists(dir.path / "out" / "old_v2.amesh"));
}

TEST_CASE("runCookCommand fails when the source path escapes the asset root", "[asset_cooker]") {
  TempDirGuard dir("cook_escaping_path");
  const fs::path assetRoot = dir.path / "assets";
  const fs::path outsideRoot = dir.path / "outside.mesh.txt";
  writeFile(outsideRoot, std::string(kValidTriangleSource));
  fs::create_directories(assetRoot);

  CookCommandRequest request;
  request.sourcePath = outsideRoot.string();
  request.assetRoot = assetRoot.string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  request.outputDir = (dir.path / "out").string();

  CHECK(runCookCommand(request) != 0);
}

TEST_CASE("runCookCommand cooking into an existing valid destination successfully overwrites it",
          "[asset_cooker]") {
  // Plan 0012 Section D10 / Verification V11: the "destination already
  // exists" case, exercised through the real cookStaticMesh() code
  // path -- not only a raw std::filesystem::rename() probe.
  TempDirGuard dir("cook_overwrite");
  const fs::path assetRoot = dir.path / "assets";
  const fs::path outputDir = dir.path / "out";
  const fs::path sourcePath = assetRoot / "mesh.mesh.txt";
  const fs::path artifactPath = outputDir / "mesh.amesh";
  const fs::path metadataPath = outputDir / "mesh.amesh.meta.txt";

  writeFile(sourcePath, std::string(kValidTriangleSource));
  CookCommandRequest request;
  request.sourcePath = sourcePath.string();
  request.assetRoot = assetRoot.string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  request.outputDir = outputDir.string();
  REQUIRE(runCookCommand(request) == 0);
  const std::string firstArtifact = readFileText(artifactPath);
  const std::string firstMetadata = readFileText(metadataPath);

  // Cook a different, still-valid mesh into the exact same destination.
  writeFile(sourcePath, std::string(kValidSquareSource));
  REQUIRE(runCookCommand(request) == 0);
  const std::string secondArtifact = readFileText(artifactPath);
  const std::string secondMetadata = readFileText(metadataPath);

  CHECK(secondArtifact != firstArtifact);
  CHECK(secondMetadata != firstMetadata);
  CHECK(findTempFiles(outputDir, "mesh.amesh").empty());
}

TEST_CASE("runCookCommand's failed cook leaves no temp file and no partial output", "[asset_cooker]") {
  TempDirGuard dir("cook_failure_no_partial");
  const fs::path assetRoot = dir.path / "assets";
  const fs::path outputDir = dir.path / "out";
  const fs::path sourcePath = assetRoot / "mesh.mesh.txt";
  writeFile(sourcePath, "not a valid mesh source\n");

  CookCommandRequest request;
  request.sourcePath = sourcePath.string();
  request.assetRoot = assetRoot.string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  request.outputDir = outputDir.string();

  REQUIRE(runCookCommand(request) != 0);
  CHECK_FALSE(fs::exists(outputDir / "mesh.amesh"));
  CHECK_FALSE(fs::exists(outputDir / "mesh.amesh.meta.txt"));
  CHECK(findTempFiles(outputDir, "mesh.amesh").empty());
}

TEST_CASE("runCookCommand's failed cook after a prior success leaves the existing valid output byte-unchanged",
          "[asset_cooker]") {
  // Plan 0012 Section D10 / Verification V11: a failed re-cook must
  // never downgrade a previously-valid artifact to a partial or
  // corrupted one.
  TempDirGuard dir("cook_failure_preserves_existing");
  const fs::path assetRoot = dir.path / "assets";
  const fs::path outputDir = dir.path / "out";
  const fs::path sourcePath = assetRoot / "mesh.mesh.txt";
  const fs::path artifactPath = outputDir / "mesh.amesh";
  const fs::path metadataPath = outputDir / "mesh.amesh.meta.txt";

  writeFile(sourcePath, std::string(kValidTriangleSource));
  CookCommandRequest request;
  request.sourcePath = sourcePath.string();
  request.assetRoot = assetRoot.string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  request.outputDir = outputDir.string();
  REQUIRE(runCookCommand(request) == 0);
  const std::string validArtifact = readFileText(artifactPath);
  const std::string validMetadata = readFileText(metadataPath);

  // Corrupt the source in place and re-cook into the same destination.
  writeFile(sourcePath, "not a valid mesh source\n");
  REQUIRE(runCookCommand(request) != 0);

  CHECK(readFileText(artifactPath) == validArtifact);
  CHECK(readFileText(metadataPath) == validMetadata);
  CHECK(findTempFiles(outputDir, "mesh.amesh").empty());
}

TEST_CASE("runCookCommand reports a genuine rename failure cleanly, with no leftover temp file", "[asset_cooker]") {
  // Forces an actual std::filesystem::rename() failure -- neither
  // POSIX nor Win32 permits renaming a regular file onto an existing
  // directory -- to exercise the failure branch of
  // writeBytesAtomically(), not only its happy path.
  TempDirGuard dir("cook_rename_failure");
  const fs::path assetRoot = dir.path / "assets";
  const fs::path outputDir = dir.path / "out";
  const fs::path sourcePath = assetRoot / "mesh.mesh.txt";
  writeFile(sourcePath, std::string(kValidTriangleSource));
  fs::create_directories(outputDir / "mesh.amesh");  // occupies the artifact's own output path as a directory

  CookCommandRequest request;
  request.sourcePath = sourcePath.string();
  request.assetRoot = assetRoot.string();
  request.catalogSourcePath = writeCatalogSourceCovering(assetRoot, dir.path / "asset_catalog.txt").string();
  request.outputDir = outputDir.string();

  REQUIRE(runCookCommand(request) != 0);
  CHECK(fs::is_directory(outputDir / "mesh.amesh"));  // left untouched, not replaced with a partial file
  CHECK(findTempFiles(outputDir, "mesh.amesh").empty());
}

TEST_CASE("Material cook keeps emissive slots distinct from their deduplicated catalog edges",
          "[asset_cooker][emissive]") {
  namespace as = atlantis::asset_system;
  using atlantis::tools::asset_cooker::test::testCatalogGuid;
  TempDirGuard dir("emissive_dependencies");
  const auto root = dir.path / "assets";
  const auto source = root / "sign.material.txt";
  const auto output = dir.path / "out";
  const auto base = testCatalogGuid("base.png");
  const auto emissive = testCatalogGuid("emissive.png");
  const auto replacement = testCatalogGuid("alternate.png");
  const std::string recipe =
      "atlantis_material_source_version: 10\n"
      "kind: pbr_direct_lit\n"
      "texture: " + as::toString(base) + "\n"
      "filter: linear\n"
      "address_mode: repeat\n"
      "base_color_factor: 1 1 1 1\n"
      "metallic_factor: 0\n"
      "roughness_factor: 0.9\n"
      "emissive_factor: 0.5 0.25 0.125\n";
  writeFile(source, recipe);
  for (const auto* path : {"base.png", "emissive.png", "alternate.png"}) writeFile(root / path, {});

  CookCommandRequest request;
  request.kind = atlantis::tools::asset_cooker::AssetKind::Material;
  request.sourcePath = source.string();
  request.assetRoot = root.string();
  request.outputDir = output.string();
  request.stampPath = (dir.path / "sign.stamp").string();
  request.catalogSourcePath = writeCatalogSourceCovering(root, dir.path / "asset_catalog.txt").string();

  for (const auto& bound : {std::optional{emissive}, std::optional{replacement},
                            std::optional{base}, std::optional<as::AssetGuid>{}}) {
    CAPTURE(bound.has_value());
    writeFile(source, bound ? recipe + "emissive_texture: " + as::toString(*bound) + "\n" : recipe);
    REQUIRE(runCookCommand(request) == 0);
    const auto records = as::parseAssetCatalogRecords(readFileText(output / "sign.amaterial.catalog.txt"));
    REQUIRE(records.isOk());
    REQUIRE(records.value().size() == 1);
    const auto& record = records.value().front();
    const auto material = as::loadPreviewMaterialAsset(record);
    REQUIRE(material.isOk());
    CHECK(material.value().textureAsset == as::assetKey(base));
    CHECK(material.value().emissiveTexture == (bound ? as::assetKey(*bound) : 0));
    CHECK(material.value().emissiveFactor[0] == 0.5f);
    CHECK(material.value().emissiveFactor[1] == 0.25f);
    CHECK(material.value().emissiveFactor[2] == 0.125f);
    std::vector<as::AssetGuid> expected{base};
    if (bound && *bound != base) expected.push_back(*bound);
    std::ranges::sort(expected);
    CHECK(record.dependencies == expected);
  }
}

TEST_CASE("Spec 0288: standalone root=assets shared ARM and mapped-mirrored materials cook cleanly while managed roles stay strict",
          "[asset_cooker][spec0288]") {
  namespace as = atlantis::asset_system;
  using atlantis::tools::asset_cooker::test::testCatalogGuid;
  TempDirGuard dir("standalone_arm_and_mirror");
  const auto root = dir.path / "assets";
  const auto output = dir.path / "out";
  const auto base = testCatalogGuid("leaf_base.png");
  const auto normal = testCatalogGuid("leaf_nor.png");
  const auto arm = testCatalogGuid("leaf_arm.png");
  for (const auto* path : {"leaf_base.png", "leaf_nor.png", "leaf_arm.png"}) writeFile(root / path, {});

  // 1. Standalone root=assets material v15 (Mask + normal + shared ARM + backface_normal: mirror).
  const auto foliageSource = root / "fern.material.txt";
  writeFile(foliageSource,
            "atlantis_material_source_version: 15\n"
            "kind: pbr_direct_lit\n"
            "texture: " + as::toString(base) + "\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1 1 1 1\n"
            "metallic_factor: 1\n"
            "roughness_factor: 1\n"
            "alpha_mode: mask\n"
            "alpha_cutoff: 0.45\n"
            "normal_map: " + as::toString(normal) + "\n"
            "metallic_roughness_map_asset: " + as::toString(arm) + "\n"
            "occlusion_map_asset: " + as::toString(arm) + "\n"
            "backface_normal: mirror\n");

  const fs::path catalogSourcePath = writeCatalogSourceCovering(root, dir.path / "asset_catalog.txt");
  CookCommandRequest request;
  request.kind = atlantis::tools::asset_cooker::AssetKind::Material;
  request.sourcePath = foliageSource.string();
  request.assetRoot = root.string();
  request.outputDir = output.string();
  request.stampPath = (dir.path / "fern.stamp").string();
  request.catalogSourcePath = catalogSourcePath.string();
  REQUIRE(runCookCommand(request) == 0);

  const auto records = as::parseAssetCatalogRecords(readFileText(output / "fern.amaterial.catalog.txt"));
  REQUIRE(records.isOk());
  REQUIRE(records.value().size() == 1);
  const auto& record = records.value().front();
  CHECK(record.artifactSchema == as::kMappedMirrorMaterialArtifactSchemaVersion);
  CHECK(record.sourceSchema == as::kMappedMirrorMaterialSourceSchemaVersion);
  // Shared ARM GUID must be deduplicated into a single dependency edge.
  std::vector<as::AssetGuid> expectedDeps{base, normal, arm};
  std::ranges::sort(expectedDeps);
  CHECK(record.dependencies == expectedDeps);

  const auto loaded = as::loadMaterialAsset(record.artifact, record.metadata, &record);
  REQUIRE(loaded.isOk());
  CHECK(loaded.value().metallicRoughnessMap == as::assetKey(arm));
  CHECK(loaded.value().occlusionMap == as::assetKey(arm));
  CHECK(loaded.value().mirrorBackfaceNormal == as::MirrorBackfaceSwitch::On);

  // 2. Managed content:texture_sample/source.png still cannot be bound into metallic_roughness_map_asset.
  const auto managedWrong = as::deriveAssetGuid(testCatalogGuid("managed_root"), "texture_sample/source.png");
  const auto badMatGuid = testCatalogGuid("bad_managed.material.txt");
  const auto badSource = root / "bad_managed.material.txt";
  writeFile(badSource,
            "atlantis_material_source_version: 11\n"
            "kind: pbr_direct_lit\n"
            "texture: " + as::toString(base) + "\n"
            "filter: linear\n"
            "address_mode: repeat\n"
            "base_color_factor: 1 1 1 1\n"
            "metallic_factor: 1\n"
            "roughness_factor: 1\n"
            "metallic_roughness_map_asset: " + as::toString(managedWrong) + "\n");
  std::vector<as::CatalogSourceEntry> entries{
      {base, as::CatalogAssetType::Texture, as::CatalogRoot::Assets, "leaf_base.png"},
      {badMatGuid, as::CatalogAssetType::Material, as::CatalogRoot::Assets, "bad_managed.material.txt"},
      {managedWrong, as::CatalogAssetType::Texture, as::CatalogRoot::Content, "texture_sample/source.png"},
  };
  const fs::path managedCatalog = dir.path / "managed_catalog.txt";
  writeFile(managedCatalog, as::serializeAssetCatalogSource(entries));
  request.sourcePath = badSource.string();
  request.catalogSourcePath = managedCatalog.string();
  CHECK(runCookCommand(request) != 0);
}
