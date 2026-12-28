#include "cook_command.h"
#include "test_catalog_source.h"

#include <catch2/catch_test_macros.hpp>

#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>
#include <vector>

// Spec 0350 P2 T7b: offline cook-physics caching, invalidation (source/config/corrupt blob), and stale blob pruning.

namespace {

namespace fs = std::filesystem;
using namespace atlantis::tools::asset_cooker;

void writeText(const fs::path& p, const std::string& s) {
  fs::create_directories(p.parent_path());
  std::ofstream out(p, std::ios::binary | std::ios::trunc);
  REQUIRE(out.good());
  out.write(s.data(), static_cast<std::streamsize>(s.size()));
}

std::string readText(const fs::path& p) {
  std::ifstream in(p, std::ios::binary);
  REQUIRE(in.good());
  std::ostringstream ss;
  ss << in.rdbuf();
  return ss.str();
}

std::string makeCubeMeshTxt(float half) {
  const float h = half;
  std::ostringstream s;
  s << "atlantis_static_mesh_source_version: 3\n"
    << "vertex_count: 8\n"
    << "index_count: 36\n"
    << "vertex: " << -h << " " << -h << " " << -h << " 0.0 0.0 0.0 0.0 0.0 -0.577350269 -0.577350269 -0.577350269\n"
    << "vertex: " << +h << " " << -h << " " << -h << " 1.0 0.0 0.0 1.0 0.0 0.577350269 -0.577350269 -0.577350269\n"
    << "vertex: " << +h << " " << +h << " " << -h << " 1.0 1.0 0.0 1.0 1.0 0.577350269 0.577350269 -0.577350269\n"
    << "vertex: " << -h << " " << +h << " " << -h << " 0.0 1.0 0.0 0.0 1.0 -0.577350269 0.577350269 -0.577350269\n"
    << "vertex: " << -h << " " << -h << " " << +h << " 0.0 0.0 1.0 0.0 0.0 -0.577350269 -0.577350269 0.577350269\n"
    << "vertex: " << +h << " " << -h << " " << +h << " 1.0 0.0 1.0 1.0 0.0 0.577350269 -0.577350269 0.577350269\n"
    << "vertex: " << +h << " " << +h << " " << +h << " 1.0 1.0 1.0 1.0 1.0 0.577350269 0.577350269 0.577350269\n"
    << "vertex: " << -h << " " << +h << " " << +h << " 0.0 1.0 1.0 0.0 1.0 -0.577350269 0.577350269 0.577350269\n"
    << "index: 0 1 2\nindex: 2 3 0\nindex: 5 4 7\nindex: 7 6 5\n"
    << "index: 4 0 3\nindex: 3 7 4\nindex: 1 5 6\nindex: 6 2 1\n"
    << "index: 4 5 1\nindex: 1 0 4\nindex: 3 2 6\nindex: 6 7 3\n";
  return s.str();
}

}  // namespace

TEST_CASE("P2 T7b: cook-physics cooks ConvexHull/TriangleMesh/HeightField, caches hits, invalidates & prunes",
          "[asset_cooker][physics3d][p2]") {
  const fs::path root = fs::temp_directory_path() / "atlantis_p2_cook_physics_test";
  std::error_code ec;
  fs::remove_all(root, ec);

  const fs::path assetsDir = root / "assets";
  const fs::path cookedDir = root / "cooked";
  const fs::path stageRoot = root / "stage";
  const fs::path catalogSrc = assetsDir / "asset_catalog.txt";
  const std::string sceneGuid = "35000000-0000-4000-8000-000000000010";
  const std::string entGuid = "35000000-0000-4000-8000-000000000101";

  writeText(assetsDir / "meshes" / "prop.mesh.txt", makeCubeMeshTxt(0.5f));
  fs::create_directories(assetsDir / "textures");
  fs::copy_file(fs::path(ATLANTIS_TEST_4ALIGNED_PNG_PATH), assetsDir / "textures" / "height.png",
                fs::copy_options::overwrite_existing);

  test::writeCatalogSourceCovering(assetsDir, catalogSrc);
  const std::string meshGuid = atlantis::asset_system::toString(test::testCatalogGuid("meshes/prop.mesh.txt"));
  const std::string texGuid = atlantis::asset_system::toString(test::testCatalogGuid("textures/height.png"));

  auto cookAssetsAndAssemble = [&]() {
    CookCommandRequest mReq{};
    mReq.kind = AssetKind::StaticMesh;
    mReq.sourcePath = (assetsDir / "meshes" / "prop.mesh.txt").generic_string();
    mReq.assetRoot = assetsDir.generic_string();
    mReq.outputDir = cookedDir.generic_string();
    mReq.catalogSourcePath = catalogSrc.generic_string();
    REQUIRE(runCookCommand(mReq) == 0);

    CookCommandRequest tReq{};
    tReq.kind = AssetKind::Texture;
    tReq.sourcePath = (assetsDir / "textures" / "height.png").generic_string();
    tReq.assetRoot = assetsDir.generic_string();
    tReq.outputDir = cookedDir.generic_string();
    tReq.colorSpace = "unorm";
    tReq.catalogSourcePath = catalogSrc.generic_string();
    REQUIRE(runCookCommand(tReq) == 0);

    const fs::path declPath = root / "decls.txt";
    const fs::path fragList = root / "frags.txt";
    writeText(declPath, "mesh\tassets\tmeshes/prop.mesh.txt\ntexture\tassets\ttextures/height.png\n");
    std::ostringstream frags;
    for (const auto& entry : fs::recursive_directory_iterator(cookedDir)) {
      if (entry.is_regular_file() && entry.path().filename().generic_string().ends_with(".catalog.txt")) {
        frags << entry.path().generic_string() << "\n";
      }
    }
    writeText(fragList, frags.str());

    CookCommandRequest aReq{};
    aReq.kind = AssetKind::AssembleCatalog;
    aReq.catalogSourcePath = catalogSrc.generic_string();
    aReq.declarationsPath = declPath.generic_string();
    aReq.fragmentListPath = fragList.generic_string();
    aReq.outPath = (cookedDir / "asset_catalog.txt").generic_string();
    REQUIRE(runCookCommand(aReq) == 0);
  };
  cookAssetsAndAssemble();

  const fs::path compManifest = cookedDir / "scene_components_manifest.json";
  const fs::path sidecar = stageRoot / "gameplay" / "scenes" / (sceneGuid + ".components.json");
  writeText(compManifest,
            "{\n"
            "  \"schema\": \"atlantis.scene_components_manifest/1\",\n"
            "  \"schemaSignature\": \"0\",\n"
            "  \"usedTypes\": [],\n"
            "  \"scenes\": [\n"
            "    {\"scene\": \"" + sceneGuid + "\", \"componentsPath\": \"gameplay/scenes/" + sceneGuid +
                ".components.json\", \"componentsSha256\": \"0\", \"entities\": []}\n"
            "  ]\n"
            "}\n");

  auto writeSidecar = [&](int shapeMode, float simpRatio) {
    std::ostringstream s;
    s << "{\n"
      << "  \"schema\": \"atlantis.scene_components/1\",\n"
      << "  \"scene\": \"" << sceneGuid << "\",\n"
      << "  \"entities\": [\n"
      << "    {\n"
      << "      \"entity\": \"" << entGuid << "\",\n"
      << "      \"components\": [\n"
      << "        {\"type\": \"Atlantis.Engine.MeshCollider3D\", \"fields\": {"
      << "\"SourceMeshAsset\": \"" << meshGuid << "\", \"LocalCenter\": [0,0,0], \"ShapeMode\": " << shapeMode
      << ", \"ConvexHullMaxError\": 0.05, \"SimplifyTargetRatio\": " << simpRatio << "}},\n"
      << "        {\"type\": \"Atlantis.Engine.HeightFieldCollider3D\", \"fields\": {"
      << "\"HeightMapAsset\": \"" << texGuid << "\", \"LocalCenter\": [0,0,0], \"Scale\": [16,4,16], "
      << "\"SampleCount\": 8, \"BlockSize\": 2}}\n"
      << "      ]\n"
      << "    }\n"
      << "  ]\n"
      << "}\n";
    writeText(sidecar, s.str());
  };
  writeSidecar(1, 1.0f);  // ConvexHull + HeightField

  const fs::path physDir = cookedDir / "physics_shapes";
  const fs::path physManifest = cookedDir / "physics_shapes_manifest.json";

  // Seed an orphan .aphysshape file to verify pruning.
  writeText(physDir / "stale_orphan.aphysshape", "stale");

  auto runPhysCook = [&]() {
    std::ostringstream err;
    CookCommandRequest req{};
    REQUIRE(parseCookArguments(
        {"--kind=cook-physics", "--catalog=" + (cookedDir / "asset_catalog.txt").generic_string(),
         "--components-manifest=" + compManifest.generic_string(), "--stage-root=" + stageRoot.generic_string(),
         "--output-dir=" + physDir.generic_string(), "--manifest-out=" + physManifest.generic_string(),
         "--project-root=" + root.generic_string()},
        req, err));
    REQUIRE(runCookCommand(req) == 0);
  };

  // 1. Fresh cook produces 2 .aphysshape files and prunes stale_orphan.aphysshape.
  runPhysCook();
  CHECK(!fs::exists(physDir / "stale_orphan.aphysshape"));
  const std::string m1 = readText(physManifest);
  CHECK(m1.find("\"shapeKind\": \"ConvexHull\"") != std::string::npos);
  CHECK(m1.find("\"shapeKind\": \"HeightField\"") != std::string::npos);

  std::vector<fs::path> blobs1;
  for (const auto& e : fs::directory_iterator(physDir)) {
    if (e.path().extension() == ".aphysshape") blobs1.push_back(e.path());
  }
  REQUIRE(blobs1.size() == 2u);

  // 2. Second cook with unchanged inputs reuses exact cached blobs (manifest identical).
  runPhysCook();
  CHECK(readText(physManifest) == m1);

  // 3. Corrupting one cached blob forces automatic re-cook & restores valid bytes.
  const std::string origBlob0 = readText(blobs1[0]);
  writeText(blobs1[0], "corrupted-bytes");
  runPhysCook();
  CHECK(readText(blobs1[0]) == origBlob0);

  // 4. Changing config (ConvexHull -> TriangleMesh with simplification 0.5) invalidates old cache & prunes old blob.
  writeSidecar(0, 0.5f);
  runPhysCook();
  const std::string m2 = readText(physManifest);
  CHECK(m2.find("\"shapeKind\": \"TriangleMesh\"") != std::string::npos);
  CHECK(m2.find("\"shapeKind\": \"ConvexHull\"") == std::string::npos);

  // 5. Changing source mesh content updates sourceSha256 & invalidates cached .aphysshape filename.
  writeText(assetsDir / "meshes" / "prop.mesh.txt", makeCubeMeshTxt(1.5f));
  cookAssetsAndAssemble();
  runPhysCook();
  const std::string m3 = readText(physManifest);
  CHECK(m3 != m2);

  std::size_t finalBlobCount = 0u;
  for (const auto& e : fs::directory_iterator(physDir)) {
    if (e.path().extension() == ".aphysshape") ++finalBlobCount;
  }
  CHECK(finalBlobCount == 2u);

  fs::remove_all(root, ec);
}
