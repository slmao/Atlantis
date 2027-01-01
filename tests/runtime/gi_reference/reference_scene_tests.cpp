#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/static_mesh_asset_data.h>

#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <string>
#include <utility>
#include <vector>

#include "catalog_scene.h"
#include "reference_scene.h"
#include "triangle_bvh.h"
#include "triangle_reference.h"

namespace {

using namespace atlantis::gi_reference;

std::vector<std::byte> makeVertexBuffer60(std::span<const std::array<float, 3>> positions) {
  constexpr std::size_t kStride = atlantis::asset_system::kMeshArtifactVertexStrideBytes;
  std::vector<std::byte> bytes(positions.size() * kStride, std::byte{0});
  for (std::size_t i = 0; i < positions.size(); ++i) {
    std::memcpy(bytes.data() + i * kStride, positions[i].data(), sizeof(float) * 3U);
  }
  return bytes;
}

}  // namespace

TEST_CASE("Spec 0370 B-02: CPU static mesh extractor decodes both 16-bit and 32-bit index schemas and rejects bad stride",
          "[gi_reference][catalog][unit]") {
  const std::vector<std::array<float, 3>> pts{{0.0f, 0.0f, 0.0f}, {1.0f, 0.0f, 0.0f}, {0.0f, 1.0f, 0.0f}};
  const auto vb = makeVertexBuffer60(pts);

  atlantis::asset_system::StaticMeshAssetData mesh16(
      vb, std::vector<std::uint16_t>{0U, 1U, 2U}, atlantis::asset_system::kMeshArtifactVertexStrideBytes);
  atlantis::asset_system::StaticMeshAssetData mesh32(
      vb, std::vector<std::uint32_t>{0U, 1U, 2U}, atlantis::asset_system::kMeshArtifactVertexStrideBytes);

  std::vector<std::array<float, 3>> outPos;
  std::vector<std::uint32_t> outIdx;
  std::string err;

  REQUIRE(extractStaticMeshGeometryCpu(mesh16, "u16_test", outPos, outIdx, err));
  REQUIRE(outPos.size() == 3U);
  REQUIRE(outIdx == std::vector<std::uint32_t>{0U, 1U, 2U});

  REQUIRE(extractStaticMeshGeometryCpu(mesh32, "u32_test", outPos, outIdx, err));
  REQUIRE(outPos.size() == 3U);
  REQUIRE(outIdx == std::vector<std::uint32_t>{0U, 1U, 2U});

  // Unsupported skinned/custom vertex stride must fail cleanly with "unsupported:".
  std::vector<std::byte> badVb(3U * 76U, std::byte{0});
  atlantis::asset_system::StaticMeshAssetData skinnedMesh(badVb, std::vector<std::uint16_t>{0U, 1U, 2U}, 76U);
  CHECK_FALSE(extractStaticMeshGeometryCpu(skinnedMesh, "skinned_test", outPos, outIdx, err));
  CHECK(err.find("unsupported:") != std::string::npos);
}

TEST_CASE("Spec 0370 B-05: mesh_room loads pbr_sphere on CPU and produces non-zero indirect GI and baffle occlusion",
          "[gi_reference][catalog][unit]") {
  const std::filesystem::path catalogPath(ATLANTIS_ASSET_CATALOG_PATH);
  LoadedReferenceScene scene{};
  std::string err;
  REQUIRE(loadBuiltInReferenceScene("mesh_room", "", "front", 40, 30, 1.0, -1.0, catalogPath, scene, err));
  CHECK(scene.surfaces.size() == 12U);  // 5 outer walls + 6 baffle faces + 1 pbr_sphere
  CHECK(scene.triangleCount > 100U);
  CHECK(scene.triScene.areaLights.size() == 1U);
  CHECK(scene.nearGridConfig.romaResolution == 96U);

  TriangleBvh bvh;
  REQUIRE(bvh.build(scene.triScene.triangles, err));

  TriangleRenderBuffers bufs{};
  REQUIRE(renderTriangleSingleBounceReference(bvh, scene.triScene, scene.camera, 40, 30, 64, 20261220U,
                                              TriangleDirectMode::AreaMc, 2, bufs, err));
  CHECK(bufs.primaryMaskPixels > 800U);
  CHECK(bufs.meanLuminance > 0.01);

  // Verify the tilted opaque baffle (surfaceId 5..10) and sphere (surfaceId 11) are both hit in primary view.
  std::size_t bafflePx = 0;
  std::size_t spherePx = 0;
  for (std::int32_t sid : bufs.surfaceIds) {
    if (sid >= 5 && sid <= 10) ++bafflePx;
    if (sid == 11) ++spherePx;
  }
  CHECK(bafflePx > 20U);
  CHECK(spherePx > 20U);
}

TEST_CASE("Spec 0381 R4: mesh_room 80x60 exact diagonal-seam pixels do not drop luminance via floor leak",
          "[gi_reference][catalog][unit]") {
  const std::filesystem::path catalogPath(ATLANTIS_ASSET_CATALOG_PATH);
  LoadedReferenceScene scene{};
  std::string err;
  REQUIRE(loadBuiltInReferenceScene("mesh_room", "", "front", 80, 60, 1.0, -1.0, catalogPath, scene, err));

  TriangleBvh bvh;
  REQUIRE(bvh.build(scene.triScene.triangles, err));
  TriangleRenderBuffers bufs{};
  REQUIRE(renderTriangleSingleBounceReference(bvh, scene.triScene, scene.camera, 80, 60, 128, 20261220U,
                                              TriangleDirectMode::AreaMc, 4, bufs, err));

  auto pixLum = [&](int x, int y) {
    const std::size_t i = (static_cast<std::size_t>(y) * 80U + static_cast<std::size_t>(x)) * 3U;
    return 0.2126 * bufs.giRgb[i] + 0.7152 * bufs.giRgb[i + 1U] + 0.0722 * bufs.giRgb[i + 2U];
  };
  REQUIRE(scene.triScene.regionIds.has_value());
  for (const auto& [sx, sy] : std::array<std::pair<int, int>, 3>{{{64, 54}, {66, 56}, {69, 59}}}) {
    const std::size_t sIdx = static_cast<std::size_t>(sy) * 80U + static_cast<std::size_t>(sx);
    const std::size_t nIdx = static_cast<std::size_t>(sy) * 80U + static_cast<std::size_t>(sx + 1);
    REQUIRE(bufs.surfaceIds[sIdx] == scene.triScene.regionIds->redWallId);
    REQUIRE(bufs.surfaceIds[nIdx] == scene.triScene.regionIds->redWallId);
    const double seamY = pixLum(sx, sy);
    const double nbrY = pixLum(sx + 1, sy);
    REQUIRE(nbrY > 0.008);
    CHECK(seamY >= 0.70 * nbrY);
  }
}

TEST_CASE("Spec 0370 B-05: pbr_material_demo catalog scene loads purely on CPU with 4 spheres and 2 pure-metal occluders",
          "[gi_reference][catalog][unit]") {
  const std::filesystem::path catalogPath(ATLANTIS_ASSET_CATALOG_PATH);
  LoadedReferenceScene scene{};
  std::string err;
  REQUIRE(loadCatalogReferenceScene(catalogPath, kPbrMaterialDemoSceneGuid, "pbr_material_demo", "active", 40, 30, 1.0,
                                    scene, err));

  CHECK(scene.instanceCount == 4U);
  CHECK(scene.pureMetalInstanceCount == 2U);
  CHECK(scene.diffuseReceiverInstanceCount == 2U);
  CHECK(scene.triScene.directionalLights.size() == 1U);
  CHECK(scene.triScene.pointLights.size() == 1U);
  CHECK(scene.nearGridConfig.romaResolution == 96U);
  CHECK(scene.nearGridConfig.useSurfaceCache);
  CHECK(scene.inputId.size() == 16U);

  TriangleBvh bvh;
  REQUIRE(bvh.build(scene.triScene.triangles, err));

  TriangleRenderBuffers bufs{};
  REQUIRE(renderTriangleSingleBounceReference(bvh, scene.triScene, scene.camera, 40, 30, 32, 20261220U,
                                              TriangleDirectMode::AreaMc, 2, bufs, err));
  // 2 dielectric spheres yield valid primary-scored pixels; 2 metallic spheres yield pure-metal solid hits.
  CHECK(bufs.primaryMaskPixels > 50U);
  CHECK(bufs.pureMetalPixels > 50U);
}

TEST_CASE("Spec 0370 B-06: catalog loader rejects missing catalog, bad GUID, and unsupported alpha/emissive/IBL scenes",
          "[gi_reference][catalog][unit]") {
  const std::filesystem::path catalogPath(ATLANTIS_ASSET_CATALOG_PATH);
  LoadedReferenceScene scene{};
  std::string err;

  // Missing catalog and unknown GUID.
  CHECK_FALSE(loadCatalogReferenceScene(catalogPath.parent_path() / "nonexistent_catalog.txt",
                                        kPbrMaterialDemoSceneGuid, "", "active", 32, 24, 1.0, scene, err));
  CHECK_FALSE(loadCatalogReferenceScene(catalogPath, "00000000-0000-0000-0000-000000000001", "", "active", 32, 24, 1.0,
                                        scene, err));
  CHECK_FALSE(loadCatalogReferenceScene(catalogPath, "not-a-guid", "", "active", 32, 24, 1.0, scene, err));
  CHECK_FALSE(loadCatalogReferenceScene(catalogPath, kPbrMaterialDemoSceneGuid, "", "front", 32, 24, 1.0, scene, err));

  // Real repository cooked scenes exercising unsupported alpha Mask (cutout_demo), alpha Blend (transparency_demo),
  // emissive surfaces (emissive_demo), and unsupported material kind (pbr_clearcoat_demo).
  CHECK_FALSE(loadCatalogReferenceScene(catalogPath, "a94e929c-a7bd-4c4c-87a6-bfb6bafc2248", "", "active", 32, 24, 1.0,
                                        scene, err));
  CHECK(err.find("unsupported:") != std::string::npos);

  CHECK_FALSE(loadCatalogReferenceScene(catalogPath, "ffc16908-04da-4389-ba80-9f9d74a736c0", "", "active", 32, 24, 1.0,
                                        scene, err));
  CHECK(err.find("unsupported:") != std::string::npos);

  CHECK_FALSE(loadCatalogReferenceScene(catalogPath, "263b35a6-e487-4380-aa77-5591d9911611", "", "active", 32, 24, 1.0,
                                        scene, err));
  CHECK(err.find("unsupported:") != std::string::npos);

  CHECK_FALSE(loadCatalogReferenceScene(catalogPath, "bc5d7ea4-df4f-4b30-94ec-1d4674135edb", "", "active", 32, 24, 1.0,
                                        scene, err));
  CHECK(err.find("unsupported:") != std::string::npos);
}

TEST_CASE("Spec 0370 B-06: runGiReference is byte-identical across runs and leaves no manifest on failure",
          "[gi_reference][catalog][unit]") {
  const std::filesystem::path catalogPath(ATLANTIS_ASSET_CATALOG_PATH);
  const std::filesystem::path tmpRoot =
      std::filesystem::temp_directory_path() / "atlantis_gi_ref_wave21b_b06_test";
  std::error_code ec;
  std::filesystem::remove_all(tmpRoot, ec);

  auto readAll = [](const std::filesystem::path& p) -> std::string {
    std::ifstream in(p, std::ios::binary);
    return std::string(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
  };

  ReferenceRunOptions opts{};
  opts.scene = "mesh_room";
  opts.sceneExplicit = true;
  opts.catalogPath = catalogPath;
  opts.camera = "front";
  opts.backend = "bvh";
  opts.backendExplicit = true;
  opts.directMode = "area-mc";
  opts.width = 24;
  opts.height = 18;
  opts.spp = 16;
  opts.seed = 20261220U;
  opts.threads = 2;
  opts.outRoot = tmpRoot / "run1";

  ReferenceRunSummary s1{};
  ReferenceRunSummary s2{};
  std::string err;
  REQUIRE(runGiReference(opts, s1, err));

  opts.outRoot = tmpRoot / "run2";
  opts.threads = 1;
  REQUIRE(runGiReference(opts, s2, err));

  CHECK(s1.inputId == s2.inputId);
  CHECK(readAll(s1.outputDir / "gi.f32.bin") == readAll(s2.outputDir / "gi.f32.bin"));
  CHECK(readAll(s1.outputDir / "manifest.json") == readAll(s2.outputDir / "manifest.json"));

  // Mutual exclusion (--scene + --scene-guid) and unsupported catalog scene must leave no manifest.json.
  ReferenceRunOptions badOpts = opts;
  badOpts.sceneGuid = kPbrMaterialDemoSceneGuid;
  badOpts.outRoot = tmpRoot / "bad_mutex";
  CHECK_FALSE(runGiReference(badOpts, s1, err));
  CHECK_FALSE(std::filesystem::exists(badOpts.outRoot));

  ReferenceRunOptions unsupOpts{};
  unsupOpts.sceneGuid = "a94e929c-a7bd-4c4c-87a6-bfb6bafc2248";  // cutout_demo (Mask alphaMode)
  unsupOpts.catalogPath = catalogPath;
  unsupOpts.camera = "active";
  unsupOpts.backend = "bvh";
  unsupOpts.width = 24;
  unsupOpts.height = 18;
  unsupOpts.spp = 8;
  unsupOpts.outRoot = tmpRoot / "bad_unsupported";
  CHECK_FALSE(runGiReference(unsupOpts, s1, err));
  CHECK(err.find("unsupported:") != std::string::npos);
  CHECK_FALSE(std::filesystem::exists(unsupOpts.outRoot));

  // Spec 0374 P1-9: failed rerun into an existing valid output dir must invalidate the prior manifest.json.
  const std::filesystem::path rerunRoot = tmpRoot / "rerun_existing";
  opts.outRoot = rerunRoot;
  opts.threads = 1;
  REQUIRE(runGiReference(opts, s1, err));
  REQUIRE(std::filesystem::exists(s1.outputDir / "manifest.json"));
  const std::string validMan = readAll(s1.outputDir / "manifest.json");
  CHECK(validMan.find("\"direct_mode\": \"area-mc\"") != std::string::npos);

  ReferenceRunOptions failSameTarget = opts;
  failSameTarget.spp = 0;  // invalid -> must fail and invalidate stale manifest.json
  CHECK_FALSE(runGiReference(failSameTarget, s2, err));
  CHECK_FALSE(std::filesystem::exists(s1.outputDir / "manifest.json"));

  std::filesystem::remove_all(tmpRoot, ec);
}

TEST_CASE("Spec 0374 D-01: GPU area-light packing supports 16 active lights after zero filtering and refuses 17",
          "[gi_reference][catalog][unit]") {
  auto makeArea = [](double x, double lumVal) {
    return TriangleAreaLight{
        .center = {x, 2.0, 0.0},
        .u = {1.0, 0.0, 0.0},
        .v = {0.0, 0.0, 1.0},
        .normal = {0.0, -1.0, 0.0},
        .halfU = 0.2,
        .halfV = 0.2,
        .radiance = {lumVal, lumVal, lumVal},
        .range = 10.0,
        .twoSided = false,
        .emitterSurfaceId = -1,
    };
  };

  // 2 zero-energy lights + 7 active lights -> all 7 active lights packed (previously truncated at 6 before filtering).
  std::vector<TriangleAreaLight> lights7;
  lights7.push_back(makeArea(-2.0, 0.0));
  lights7.push_back(makeArea(-1.0, 0.0));
  for (int i = 0; i < 7; ++i) lights7.push_back(makeArea(static_cast<double>(i), 5.0 + i));
  std::vector<atlantis::renderer::AreaLightGpu> gpuOut;
  std::string err;
  REQUIRE(convertAreaLightsGpu(lights7, gpuOut, err));
  REQUIRE(gpuOut.size() == 7U);
  CHECK(gpuOut[6].centerAndHalfW[0] == Catch::Approx(6.0f));

  // Exactly 16 active lights + 2 zero-energy lights -> succeeds with 16 packed.
  std::vector<TriangleAreaLight> lights16;
  lights16.push_back(makeArea(-5.0, 0.0));
  for (int i = 0; i < 16; ++i) lights16.push_back(makeArea(static_cast<double>(i), 2.0));
  lights16.push_back(makeArea(99.0, 0.0));
  REQUIRE(convertAreaLightsGpu(lights16, gpuOut, err));
  REQUIRE(gpuOut.size() == 16U);
  CHECK(gpuOut[15].centerAndHalfW[0] == Catch::Approx(15.0f));

  // 17 active lights -> fails loudly instead of silently truncating.
  lights16.push_back(makeArea(16.0, 2.0));
  CHECK_FALSE(convertAreaLightsGpu(lights16, gpuOut, err));
  CHECK(gpuOut.empty());
  CHECK(err.find("16") != std::string::npos);
}
