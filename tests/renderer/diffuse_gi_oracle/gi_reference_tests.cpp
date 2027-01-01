#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <cmath>
#include <filesystem>
#include <limits>
#include <vector>

#include "cornell_scene.h"
#include "gi_reference_io.h"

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
