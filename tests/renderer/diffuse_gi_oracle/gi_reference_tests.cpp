#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <cmath>
#include <filesystem>
#include <limits>
#include <vector>

#include "cornell_lighting_reference.h"
#include "cornell_scene.h"
#include "gi_reference_io.h"
#include "triangle_bvh.h"
#include "triangle_reference.h"

#include <random>

namespace {

using namespace atlantis::gi_reference;
using namespace atlantis::diffuse_gi_oracle;

}  // namespace

TEST_CASE("Spec 0369 M1: input_id is deterministic and normalizes signed zero", "[gi_reference][unit]") {
  const CornellScene scene = makeCanonicalCornellScene();
  auto a = makeCornellInputIdentity(scene, "cornell", "front", scene.camFront, 80, 60, 1.0, 0.0);
  auto b = makeCornellInputIdentity(scene, "cornell", "front", scene.camFront, 80, 60, 1.0, 0.0);
  CHECK(computeInputId(a) == computeInputId(b));
  CHECK(computeInputId(a).size() == 16U);

  // -0.0 and +0.0 must yield identical hashes across toolchains.
  b.viewMatrix[3] = -0.0f;
  b.partitionThickness = -0.0;
  CHECK(computeInputId(a) == computeInputId(b));

  // Changing camera, light scale, or partition thickness must change input_id.
  auto c = makeCornellInputIdentity(scene, "cornell", "offscreen_red", scene.camOffscreenRed, 80, 60, 1.0, 0.0);
  CHECK(computeInputId(a) != computeInputId(c));

  auto d = makeCornellInputIdentity(scene, "cornell", "front", scene.camFront, 80, 60, 2.0, 0.0);
  CHECK(computeInputId(a) != computeInputId(d));

  const CornellScene partScene = makeCanonicalCornellScene(6.0 / 96.0);
  auto e = makeCornellInputIdentity(partScene, "cornell_partition", "front", partScene.camFront, 80, 60, 1.0, 6.0 / 96.0);
  CHECK(computeInputId(a) != computeInputId(e));
}

TEST_CASE("Spec 0369 M1: mask.u8.bin semantics and binary array round-trip reject non-finite values",
          "[gi_reference][unit]") {
  CHECK_FALSE(isPrimaryScoredMask(0U));
  CHECK_FALSE(isPrimaryScoredMask(kMaskSolidHit));
  CHECK_FALSE(isPrimaryScoredMask(kMaskSolidHit | kMaskEmitter | kMaskValidReceiver));
  CHECK(isPrimaryScoredMask(kMaskSolidHit | kMaskValidReceiver));

  const auto tmpDir = std::filesystem::temp_directory_path() / "atlantis_gi_ref_io_test";
  std::error_code ec;
  std::filesystem::remove_all(tmpDir, ec);

  const std::vector<float> rgb{0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f};
  CaptureFileEntry entry{};
  std::string err;
  REQUIRE(writeFloat32Array(tmpDir / "gi.f32.bin", rgb, entry, kSemanticDiffuseIndirect, 3, err));
  CHECK(entry.bytes == 24U);
  CHECK(entry.channels == 3);
  CHECK(entry.semantic == kSemanticDiffuseIndirect);
  CHECK(entry.fnv1a64.size() == 16U);

  std::vector<float> readBack;
  REQUIRE(readFloat32Array(tmpDir / "gi.f32.bin", 6U, readBack, err));
  CHECK(readBack == rgb);
  CHECK_FALSE(readFloat32Array(tmpDir / "gi.f32.bin", 5U, readBack, err));

  const std::vector<float> badNan{0.1f, std::numeric_limits<float>::quiet_NaN(), 0.2f};
  CHECK_FALSE(writeFloat32Array(tmpDir / "bad.f32.bin", badNan, entry, kSemanticDiffuseIndirect, 3, err));

  const std::vector<std::int32_t> ids{0, 1, -1, 2};
  REQUIRE(writeInt32Array(tmpDir / "surface_id.i32.bin", ids, entry, kSemanticSurfaceId, err));
  std::vector<std::int32_t> idsOut;
  REQUIRE(readInt32Array(tmpDir / "surface_id.i32.bin", 4U, idsOut, err));
  CHECK(idsOut == ids);

  const std::vector<std::uint8_t> mask{0x05U, 0x03U, 0x00U, 0x05U};
  REQUIRE(writeUint8Array(tmpDir / "mask.u8.bin", mask, entry, kSemanticMask, err));
  std::vector<std::uint8_t> maskOut;
  REQUIRE(readUint8Array(tmpDir / "mask.u8.bin", 4U, maskOut, err));
  CHECK(maskOut == mask);

  const CornellScene scene = makeCanonicalCornellScene();
  CaptureManifest manifest{};
  manifest.input = makeCornellInputIdentity(scene, "cornell", "front", scene.camFront, 2, 2, 1.0, 0.0);
  manifest.inputId = computeInputId(manifest.input);
  manifest.generation.kind = "ref";
  manifest.generation.backend = "analytic";
  manifest.files.push_back(entry);
  REQUIRE(writeManifestAtomic(tmpDir, manifest, err, extractCornellRegionIds(scene)));
  CHECK(std::filesystem::exists(tmpDir / "manifest.json"));
  CHECK_FALSE(std::filesystem::exists(tmpDir / "manifest.json.tmp"));

  std::filesystem::remove_all(tmpDir, ec);
}

TEST_CASE("Spec 0369 M1: alignment diff separates 1px ID boundary band from interior mismatches",
          "[gi_reference][unit]") {
  // 5x5 image split at column x=2: left half ID=1, right half ID=2.
  constexpr int kW = 5;
  constexpr int kH = 5;
  std::vector<std::int32_t> ref(kW * kH, 1);
  for (int y = 0; y < kH; ++y) {
    for (int x = 2; x < kW; ++x) ref[std::size_t(y) * kW + std::size_t(x)] = 2;
  }
  auto gpu = ref;
  // Flip one pixel on the 1px boundary (x=1, y=2) -> interior remains 100%.
  gpu[2U * kW + 1U] = 2;
  const auto bReport = computeAlignmentDiff(ref, gpu, kW, kH);
  CHECK(bReport.totalPixels == 25U);
  CHECK(bReport.fullMismatchCount == 1U);
  CHECK(bReport.interiorMismatchCount == 0U);
  CHECK(bReport.interiorMatchRate == Catch::Approx(1.0));

  // Flip one strictly interior pixel (x=4, y=2) -> interior mismatch increments.
  gpu[2U * kW + 4U] = 9;
  const auto iReport = computeAlignmentDiff(ref, gpu, kW, kH);
  CHECK(iReport.fullMismatchCount == 2U);
  CHECK(iReport.interiorMismatchCount == 1U);
  CHECK(iReport.interiorMatchRate < 1.0);
  REQUIRE(iReport.firstMismatches.size() == 2U);
  CHECK(iReport.firstMismatches[1].x == 4);
  CHECK(iReport.firstMismatches[1].y == 2);
}

TEST_CASE("Spec 0370 B-01: BVH matches brute-force across 100,000 fixed-seed rays including ties",
          "[gi_reference][bvh][unit]") {
  const CornellScene cornell = makeCanonicalCornellScene(6.0 / 96.0);
  TriangleSceneData triScene = triangulateCornellScene(cornell, 1.0);
  // Add a coplanar duplicate triangle with higher primitiveId to verify deterministic tie-breaking.
  TrianglePrimitive dup = triScene.triangles[0];
  dup.primitiveId = static_cast<std::uint32_t>(triScene.triangles.size());
  triScene.triangles.push_back(dup);

  TriangleBvh bvh;
  std::string err;
  REQUIRE(bvh.build(triScene.triangles, err));
  CHECK(bvh.stats().builtTriangles == triScene.triangles.size());
  CHECK(bvh.stats().skippedZeroAreaTriangles == 0U);

  std::mt19937 rng(20270101U);
  auto u01 = [&]() { return (static_cast<double>(rng()) + 0.5) / 4294967296.0; };

  constexpr int kRays = 100'000;
  int hitCount = 0;
  for (int i = 0; i < kRays; ++i) {
    const Vec3d o{(u01() * 2.0 - 1.0) * 3.1, (u01() * 2.0 - 1.0) * 3.1, (u01() * 2.0 - 1.0) * 3.1};
    const double z = u01() * 2.0 - 1.0;
    const double phi = 2.0 * kPi * u01();
    const double r = std::sqrt(std::max(0.0, 1.0 - z * z));
    const Vec3d d{r * std::cos(phi), z, r * std::sin(phi)};
    const double tMax = (i % 3 == 0) ? (0.5 + u01() * 6.0) : std::numeric_limits<double>::infinity();

    const TriangleHit hBvh = bvh.closestHit(o, d, 1e-6, tMax);
    const TriangleHit hBrute = bvh.closestHitBruteForce(o, d, 1e-6, tMax);
    REQUIRE(hBvh.hit() == hBrute.hit());
    if (hBvh.hit()) {
      ++hitCount;
      const double tol = 1e-6 * std::max(1.0, std::abs(hBrute.t));
      REQUIRE(std::abs(hBvh.t - hBrute.t) <= tol);
      REQUIRE(hBvh.primitiveId == hBrute.primitiveId);
    }

    const bool occBvh = bvh.occluded(o, d, 1e-6, tMax);
    const bool occBrute = bvh.occludedBruteForce(o, d, 1e-6, tMax);
    REQUIRE(occBvh == occBrute);
  }
  CHECK(hitCount > 50'000);
}

TEST_CASE("Spec 0370 B-02: BVH edge cases, watertight shared edges, tMax shadows, mirrored winding & degenerate inputs",
          "[gi_reference][bvh][unit]") {
  // Empty BVH behaves cleanly.
  TriangleBvh emptyBvh;
  std::string err;
  REQUIRE(emptyBvh.build({}, err));
  CHECK(emptyBvh.empty());
  CHECK_FALSE(emptyBvh.closestHit({0, 0, 0}, {0, 0, -1}).hit());
  CHECK_FALSE(emptyBvh.occluded({0, 0, 0}, {0, 0, -1}, 0.0, 10.0));

  // Two-triangle unit square in z=0 plane sharing diagonal (0,0)-(1,1) + thin slab at z=0.001 + light behind at z=2.
  const std::array<std::array<float, 3>, 4> quadPos{{{0, 0, 0}, {1, 0, 0}, {1, 1, 0}, {0, 1, 0}}};
  const std::array<std::uint32_t, 6> quadIdx{0, 1, 2, 0, 2, 3};
  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};

  std::vector<TrianglePrimitive> tris;
  std::size_t skippedZero = 0;
  REQUIRE(appendTransformedTriangles(idMat, quadPos, quadIdx, 0U, 10, 0U, false, tris, skippedZero, err));

  // Thin 1 mm slab parallel at z = -0.001.
  std::array<float, 16> slabMat = idMat;
  slabMat[14] = -0.001f;
  REQUIRE(appendTransformedTriangles(slabMat, quadPos, quadIdx, 1U, 11, 0U, false, tris, skippedZero, err));

  // Mirrored transform (negative det) on a quad covering [0,1]x[0,1] at z = 5 -> winding repaired so normal stays +Z.
  std::array<float, 16> mirrorMat = idMat;
  mirrorMat[0] = -1.0f;
  mirrorMat[12] = 1.0f;
  mirrorMat[14] = 5.0f;
  const std::size_t beforeMirror = tris.size();
  REQUIRE(appendTransformedTriangles(mirrorMat, quadPos, quadIdx, 2U, 12, 0U, false, tris, skippedZero, err));
  REQUIRE(tris.size() == beforeMirror + 2U);
  CHECK(tris[beforeMirror].geomNormal.z == Catch::Approx(1.0));

  // Zero-area triangle is counted and skipped cleanly.
  const std::array<std::array<float, 3>, 3> zeroPos{{{0, 0, 0}, {1, 0, 0}, {2, 0, 0}}};
  const std::array<std::uint32_t, 3> zeroIdx{0, 1, 2};
  REQUIRE(appendTransformedTriangles(idMat, zeroPos, zeroIdx, 3U, 13, 0U, false, tris, skippedZero, err));
  CHECK(skippedZero == 1U);

  TriangleBvh bvh;
  REQUIRE(bvh.build(tris, err));

  // Watertightness along exact shared diagonal (u, u, 0): zero leaks across 256 axis-parallel & negative-dir rays.
  for (int i = 1; i < 256; ++i) {
    const double u = static_cast<double>(i) / 256.0;
    const TriangleHit h = bvh.closestHit({u, u, 2.0}, {0.0, 0.0, -1.0}, 0.0, 10.0);
    REQUIRE(h.hit());
    CHECK(h.surfaceId == 10);
    CHECK(h.t == Catch::Approx(2.0).margin(1e-9));
  }

  // Origin inside AABB & thin-slab self-intersection guard using offsetRayOrigin.
  const Vec3d hitPt{0.5, 0.5, 0.0};
  const Vec3d offOrig = offsetRayOrigin(hitPt, {0.0, 0.0, 1.0}, 1.0);
  CHECK_FALSE(bvh.occluded(offOrig, {0.0, 0.0, 1.0}, 0.0, 4.999));  // No self-hit, misses z=5 wall before tMax.
  CHECK(bvh.occluded(offOrig, {0.0, 0.0, 1.0}, 0.0, 5.01));        // Hits z=5 wall when inside tMax.
  // Light at z = 2.0, occluder behind light at z = 5.0 -> MUST NOT occlude (tMax = 2.0).
  CHECK_FALSE(bvh.occluded({0.5, 0.5, 0.5}, {0.0, 0.0, 1.0}, 0.0, 1.5));
  // Occluder at z = 0 between origin z = -0.5 and light z = 1.0 -> MUST occlude.
  CHECK(bvh.occluded({0.5, 0.5, -0.5}, {0.0, 0.0, 1.0}, 0.0, 1.5));

  // Malformed inputs fail loudly.
  std::array<float, 16> singularMat = idMat;
  singularMat[0] = 0.0f;
  CHECK_FALSE(appendTransformedTriangles(singularMat, quadPos, quadIdx, 4U, 14, 0U, false, tris, skippedZero, err));
  const std::array<std::uint32_t, 3> oobIdx{0, 1, 99};
  CHECK_FALSE(appendTransformedTriangles(idMat, quadPos, oobIdx, 4U, 14, 0U, false, tris, skippedZero, err));
  const std::array<std::uint32_t, 4> badCountIdx{0, 1, 2, 3};
  CHECK_FALSE(appendTransformedTriangles(idMat, quadPos, badCountIdx, 4U, 14, 0U, false, tris, skippedZero, err));
  const std::array<std::array<float, 3>, 3> nanPos{{{0, 0, 0}, {std::numeric_limits<float>::quiet_NaN(), 0, 0}, {0, 1, 0}}};
  CHECK_FALSE(appendTransformedTriangles(idMat, nanPos, zeroIdx, 4U, 14, 0U, false, tris, skippedZero, err));
}

TEST_CASE("Spec 0370 B-03: Triangulated Cornell BVH matches Wave 21A analytic oracle within B-03 bounds",
          "[gi_reference][bvh][unit]") {
  const CornellScene cornell = makeCanonicalCornellScene();
  const TriangleSceneData triScene = triangulateCornellScene(cornell, 1.0);
  TriangleBvh bvh;
  std::string err;
  REQUIRE(bvh.build(triScene.triangles, err));

  constexpr int kW = 80;
  constexpr int kH = 60;
  constexpr int kSpp = 128;
  constexpr std::uint32_t kSeed = 20261220U;

  for (const bool isFront : {true, false}) {
    const CornellCamera& cam = isFront ? cornell.camFront : cornell.camOffscreenRed;
    const auto analytic = renderCornellSingleBounceReference(cornell, cam, kW, kH, kSpp, kSeed, nullptr);
    const TriangleCamera triCam = makeTriangleCameraFromCornell(cam, kW, kH);

    TriangleRenderBuffers bvhBuf;
    REQUIRE(renderTriangleSingleBounceReference(bvh, triScene, triCam, kW, kH, kSpp, kSeed,
                                                TriangleDirectMode::CornellGrid4, 4, bvhBuf, err));

    // Verify single-thread vs 4-thread byte determinism on front camera.
    if (isFront) {
      TriangleRenderBuffers bvhSingle;
      REQUIRE(renderTriangleSingleBounceReference(bvh, triScene, triCam, kW, kH, kSpp, kSeed,
                                                  TriangleDirectMode::CornellGrid4, 1, bvhSingle, err));
      CHECK(bvhBuf.giRgb == bvhSingle.giRgb);
    }

    const auto align = computeAlignmentDiff(analytic.surfaceId, bvhBuf.surfaceIds, kW, kH);
    CHECK(align.interiorMatchRate >= 0.999);

    double maxDepthDiff = 0.0;
    double minNormalDot = 1.0;
    double diffSq = 0.0;
    double refSq = 0.0;
    double sumYr = 0.0;
    double sumYb = 0.0;
    for (std::size_t i = 0; i < bvhBuf.mask.size(); ++i) {
      if (analytic.surfaceId[i] >= 0 && analytic.surfaceId[i] == bvhBuf.surfaceIds[i]) {
        maxDepthDiff = std::max(maxDepthDiff, std::abs(static_cast<double>(analytic.depth[i]) - bvhBuf.depthM[i]));
        const Vec3d na = analytic.worldNormal[i];
        const Vec3d nb{bvhBuf.normalRgb[3U * i], bvhBuf.normalRgb[3U * i + 1U], bvhBuf.normalRgb[3U * i + 2U]};
        minNormalDot = std::min(minNormalDot, na.dot(nb));
      }
      if (!isPrimaryScoredMask(bvhBuf.mask[i])) continue;
      const double rr = analytic.giOnly[i].x, rg = analytic.giOnly[i].y, rb = analytic.giOnly[i].z;
      const double br = bvhBuf.giRgb[3U * i], bg = bvhBuf.giRgb[3U * i + 1U], bb = bvhBuf.giRgb[3U * i + 2U];
      diffSq += (br - rr) * (br - rr) + (bg - rg) * (bg - rg) + (bb - rb) * (bb - rb);
      refSq += rr * rr + rg * rg + rb * rb;
      sumYr += 0.2126 * rr + 0.7152 * rg + 0.0722 * rb;
      sumYb += 0.2126 * br + 0.7152 * bg + 0.0722 * bb;
    }
    const double nrmse = std::sqrt(diffSq / std::max(refSq, 1e-18));
    const double bias = std::abs(sumYb - sumYr) / std::max(sumYr, 1e-18);
    CHECK(maxDepthDiff <= 1e-4);
    CHECK(minNormalDot >= 0.999);
    CHECK(nrmse <= 0.02);
    CHECK(bias <= 0.01);
  }
}

TEST_CASE("Spec 0370 B-04: Point-light half-range attenuation, occlusion, black zero & albedo linearity",
          "[gi_reference][bvh][unit]") {
  const std::array<float, 16> idMat{1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
  const std::array<std::array<float, 3>, 4> floorPos{{{-2, 0, -2}, {-2, 0, 2}, {2, 0, 2}, {2, 0, -2}}};
  const std::array<std::uint32_t, 6> qIdx{0, 1, 2, 0, 2, 3};

  TriangleSceneData scene{};
  scene.materials.push_back(TriangleMaterial{.linearAlbedo = {0.8, 0.8, 0.8}});
  std::size_t skipped = 0;
  std::string err;
  REQUIRE(appendTransformedTriangles(idMat, floorPos, qIdx, 0U, 0, 0U, false, scene.triangles, skipped, err));
  // Point light directly above origin at y = 4.0 with range = 8.0 -> attenuation = 1 - 4/8 = 0.5 exact.
  scene.pointLights.push_back(TrianglePointLight{
      .position = {0.0, 4.0, 0.0}, .range = 8.0, .color = {1.0, 1.0, 1.0}, .intensity = 6.0});

  TriangleBvh bvh;
  REQUIRE(bvh.build(scene.triangles, err));
  const TriangleHit hit = bvh.closestHit({0.0, 2.0, 0.0}, {0.0, -1.0, 0.0});
  REQUIRE(hit.hit());
  const Vec3d directOpen =
      evaluateTriangleDirectExitant(bvh, scene, hit, {0.0, 0.0, 0.0}, {0.0, 1.0, 0.0}, TriangleDirectMode::AreaMc, 0.5, 0.5);
  // Note: origin offsets by 1e-5 along +Y, so dist = 4 - 1e-5 -> atten = 0.5 + 1.25e-6; check <= 1e-5 / exact formula.
  const double expected = 0.8 * (6.0 * (1.0 - (4.0 - 1e-5) / 8.0)) / kPi;
  CHECK(std::abs(directOpen.x - expected) <= 1e-6);
  CHECK(std::abs((directOpen.x * kPi / (0.8 * 6.0)) - 0.5) <= 2e-6);

  // Add an occluder quad at y = 2.0 blocking the point light -> direct drops to exact zero.
  const std::array<std::array<float, 3>, 4> occPos{{{-1, 2, -1}, {-1, 2, 1}, {1, 2, 1}, {1, 2, -1}}};
  REQUIRE(appendTransformedTriangles(idMat, occPos, qIdx, 1U, 1, 0U, false, scene.triangles, skipped, err));
  REQUIRE(bvh.build(scene.triangles, err));
  const Vec3d directOcc =
      evaluateTriangleDirectExitant(bvh, scene, hit, {0.0, 0.0, 0.0}, {0.0, 1.0, 0.0}, TriangleDirectMode::AreaMc, 0.5, 0.5);
  CHECK(directOcc.x == 0.0);
  CHECK(directOcc.y == 0.0);
  CHECK(directOcc.z == 0.0);

  // Zero-light black check & halving receiver albedo halves single-bounce output (<= 1e-4 relative error).
  const CornellScene cornell = makeCanonicalCornellScene();
  const TriangleCamera cam = makeTriangleCameraFromCornell(cornell.camFront, 40, 30);
  const TriangleSceneData darkScene = triangulateCornellScene(cornell, 0.0);
  TriangleBvh darkBvh;
  REQUIRE(darkBvh.build(darkScene.triangles, err));
  TriangleRenderBuffers darkBuf;
  REQUIRE(renderTriangleSingleBounceReference(darkBvh, darkScene, cam, 40, 30, 32, 20261220U,
                                              TriangleDirectMode::AreaMc, 2, darkBuf, err));
  for (float v : darkBuf.giRgb) CHECK(v == 0.0f);

  TriangleSceneData litFull = triangulateCornellScene(cornell, 1.0);
  TriangleBvh litBvh;
  REQUIRE(litBvh.build(litFull.triangles, err));
  TriangleRenderBuffers fullBuf;
  REQUIRE(renderTriangleSingleBounceReference(litBvh, litFull, cam, 40, 30, 64, 20261220U,
                                              TriangleDirectMode::CornellGrid4, 2, fullBuf, err));
  // Halve ONLY the back wall's albedo (surfaceId == backWallId) while keeping all bouncers untouched.
  // Check pixels on backWall (which cannot hit backWall itself since room is convex!).
  TriangleSceneData litHalf = litFull;
  for (std::size_t i = 0; i < cornell.rects.size(); ++i) {
    if (cornell.rects[i].surfaceId == cornell.backWallId) {
      litHalf.materials[i].linearAlbedo = litHalf.materials[i].linearAlbedo * 0.5;
    }
  }
  TriangleRenderBuffers halfBuf;
  REQUIRE(renderTriangleSingleBounceReference(litBvh, litHalf, cam, 40, 30, 64, 20261220U,
                                              TriangleDirectMode::CornellGrid4, 2, halfBuf, err));
  double sumFull = 0.0;
  double sumHalf = 0.0;
  int backPx = 0;
  for (std::size_t i = 0; i < fullBuf.surfaceIds.size(); ++i) {
    if (fullBuf.surfaceIds[i] == cornell.backWallId && isPrimaryScoredMask(fullBuf.mask[i])) {
      sumFull += fullBuf.giRgb[3U * i];
      sumHalf += halfBuf.giRgb[3U * i];
      ++backPx;
    }
  }
  REQUIRE(backPx > 50);
  REQUIRE(sumFull > 0.0);
  CHECK(std::abs((sumHalf / sumFull) - 0.5) <= 1e-4);
}
