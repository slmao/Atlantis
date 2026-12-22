#include <cmath>
#include <cstdint>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include "cornell_lighting_reference.h"
#include "cornell_scene.h"
#include "roma_geometry_oracle.h"

namespace {

using namespace atlantis::diffuse_gi_oracle;

double relChannelMaxDelta(Vec3 a, Vec3 b) {
  const double denom = std::max({std::abs(a.x), std::abs(a.y), std::abs(a.z),
                                 std::abs(b.x), std::abs(b.y), std::abs(b.z), 1e-6});
  return std::max({std::abs(a.x - b.x), std::abs(a.y - b.y), std::abs(a.z - b.z)}) / denom;
}

}  // namespace

TEST_CASE("Spec 0257 R1: canonical Cornell scene, partition variant, and dual cameras",
          "[renderer][diffuse_gi_oracle]") {
  const CornellScene scene = makeCanonicalCornellScene();
  REQUIRE(static_cast<int>(scene.rects.size()) == kCanonicalSurfaceCount);
  for (int i = 0; i < kCanonicalSurfaceCount; ++i) CHECK(scene.rects[i].surfaceId == i);
  CHECK(scene.light.containsCeilingPoint({0.0, 2.775, 0.0}));
  CHECK_FALSE(scene.light.containsCeilingPoint({2.0, 2.775, 0.0}));

  const CornellScene withPartition = makeCanonicalCornellScene(0.05);
  CHECK(static_cast<int>(withPartition.rects.size()) == kCanonicalSurfaceCount + 6);

  const SurfaceRadianceAtlas atlas = buildCornellSurfaceRadianceAtlas(scene, 32);
  const auto front = renderCornellSingleBounceReference(scene, scene.camFront, 80, 60, 1, 1u, &atlas);
  const auto offscreen = renderCornellSingleBounceReference(scene, scene.camOffscreenRed, 48, 36, 1, 1u, &atlas);
  CHECK(front.giRegionMeans.redWallPixels > 0);
  CHECK(front.giRegionMeans.tallBoxRedPixels > 0);
  CHECK(front.giRegionMeans.shortBoxGreenPixels > 0);
  CHECK(offscreen.giRegionMeans.redWallPixels == 0);
  CHECK(offscreen.giRegionMeans.tallBoxRedPixels > 20);
}

TEST_CASE("Spec 0257 R2: bit-scan self-test, 128^3 ROMA-2Z oracle thresholds, and export round-trip",
          "[renderer][diffuse_gi_oracle]") {
  REQUIRE(runBitScanSelfTest());

  const CornellScene scene = makeCanonicalCornellScene();
  const RomaOracleReport report = runCornellRomaOracle(scene, 128, 20261220u);
  CHECK(report.freeSpaceProbeCount == 1144);
  CHECK(report.wallOriginCount > 500);
  CHECK(report.roma2zVolume.fnPct() < 0.1);
  CHECK(report.roma2zVolume.fpPct() < 3.0);
  CHECK(report.roma2zVolume.latePct() < 1.0);
  CHECK(report.roma2zVolume.fnPct() <= report.roma1zVolume.fnPct());

  int confusionSum = 0;
  for (int r = 0; r < kCanonicalSurfaceCount; ++r) {
    for (int c = 0; c < kCanonicalSurfaceCount; ++c) confusionSum += report.roma2zVolume.surfaceConfusion[r][c];
  }
  CHECK(confusionSum == report.roma2zVolume.refHits - report.roma2zVolume.falseNegatives);

  // Packed BOM + axis-column export round-trip for Spec 0258 GPU parity reuse.
  const BomGrid bom96(96, scene);
  CHECK(bom96.wordsPerColumn() == 3);
  CHECK(bom96.packedWords().size() == static_cast<std::size_t>(96 * 96 * 3));

  const BomGrid bom64(64, scene);
  const auto axes = generateStratifiedAxes(64, 20261220u, 1);
  REQUIRE_FALSE(axes.empty());
  const auto cols = buildAxisPackedColumns(bom64, axes[0], true);
  CHECK(cols.size() == static_cast<std::size_t>(64 * 64 * 2));
  const double hitPos = traceAxisPackedColumns(cols, 64, axes[0], {0.0, 0.0, 0.0}, +1);
  const double hitNeg = traceAxisPackedColumns(cols, 64, axes[0], {0.0, 0.0, 0.0}, -1);
  CHECK((std::isfinite(hitPos) || std::isfinite(hitNeg)));
}

TEST_CASE("Spec 0257 R3: 32x32 and 64x64 analytical surface radiance maps and emitter masking",
          "[renderer][diffuse_gi_oracle]") {
  const CornellScene scene = makeCanonicalCornellScene();
  const SurfaceRadianceAtlas atlas32 = buildCornellSurfaceRadianceAtlas(scene, 32);
  const SurfaceRadianceAtlas atlas64 = buildCornellSurfaceRadianceAtlas(scene, 64);

  REQUIRE(atlas32.surfaceCount == kCanonicalSurfaceCount);
  REQUIRE(atlas32.linearTexels.size() == static_cast<std::size_t>(kCanonicalSurfaceCount * 32 * 32));
  REQUIRE(atlas64.linearTexels.size() == static_cast<std::size_t>(kCanonicalSurfaceCount * 64 * 64));

  for (const Vec3& c : atlas32.linearTexels) {
    REQUIRE(std::isfinite(c.x));
    REQUIRE(std::isfinite(c.y));
    REQUIRE(std::isfinite(c.z));
    REQUIRE(c.x >= 0.0);
    REQUIRE(c.y >= 0.0);
    REQUIRE(c.z >= 0.0);
  }
  const Vec3 ceilingEmitterCenter = atlas32.sample(scene.ceilingId, 0.5, 0.5);
  CHECK(ceilingEmitterCenter.x == 0.0);
  CHECK(ceilingEmitterCenter.y == 0.0);
  CHECK(ceilingEmitterCenter.z == 0.0);

  const Vec3 floorCenter32 = atlas32.sample(scene.floorId, 0.5, 0.5);
  const Vec3 floorCenter64 = atlas64.sample(scene.floorId, 0.5, 0.5);
  CHECK(floorCenter32.x > 0.05);
  CHECK(relChannelMaxDelta(floorCenter32, floorCenter64) < 0.05);

  const auto packed1x = atlas32.packRgba16f(1.0);
  const auto packed2x = atlas32.packRgba16f(2.0);
  REQUIRE(packed1x.size() == static_cast<std::size_t>(kCanonicalSurfaceCount * 32 * 32 * 4));
  const std::size_t floorMid = (static_cast<std::size_t>(scene.floorId) * 32 * 32 + 16 * 32 + 16) * 4;
  CHECK(halfToFloat(packed2x[floorMid]) == Catch::Approx(2.0f * halfToFloat(packed1x[floorMid])).epsilon(0.01));
}

TEST_CASE("Spec 0257 R4: constant/black invariants and 1024 vs 2048 spp GI convergence",
          "[renderer][diffuse_gi_oracle]") {
  const EnergyInvariantReport inv = verifyConstantAndBlackInvariants(16);
  CHECK(inv.nonFiniteCount == 0);
  CHECK(inv.constantRelErrFp32 < 1e-3);
  CHECK(inv.constantRelErrFp16 < 1e-2);
  CHECK(inv.blackMaxAbs == 0.0);

  const CornellScene scene = makeCanonicalCornellScene();
  const SurfaceRadianceAtlas atlas = buildCornellSurfaceRadianceAtlas(scene, 32);
  const auto ref1024 = renderCornellSingleBounceReference(scene, scene.camFront, 48, 36, 1024, 20261220u, &atlas);
  const auto ref2048 = renderCornellSingleBounceReference(scene, scene.camFront, 48, 36, 2048, 20261221u, &atlas);
  const auto off1024 = renderCornellSingleBounceReference(scene, scene.camOffscreenRed, 32, 24, 1024, 20261222u, &atlas);
  const auto off2048 = renderCornellSingleBounceReference(scene, scene.camOffscreenRed, 32, 24, 2048, 20261223u, &atlas);

  for (const Vec3& g : ref1024.giOnly) {
    REQUIRE(std::isfinite(g.x));
    REQUIRE(std::isfinite(g.y));
    REQUIRE(std::isfinite(g.z));
    REQUIRE(g.x >= 0.0);
    REQUIRE(g.y >= 0.0);
    REQUIRE(g.z >= 0.0);
  }
  REQUIRE(off1024.giRegionMeans.tallBoxRedPixels > 10);
  REQUIRE(ref1024.giRegionMeans.shortBoxGreenPixels > 5);
  CHECK(relChannelMaxDelta(off1024.giRegionMeans.tallBoxRedFace, off2048.giRegionMeans.tallBoxRedFace) < 0.01);
  CHECK(relChannelMaxDelta(ref1024.giRegionMeans.shortBoxGreenFace, ref2048.giRegionMeans.shortBoxGreenFace) < 0.01);
  CHECK(relChannelMaxDelta(ref1024.giRegionMeans.backWall, ref2048.giRegionMeans.backWall) < 0.01);
  CHECK(relChannelMaxDelta(ref1024.giRegionMeans.floor, ref2048.giRegionMeans.floor) < 0.01);
  CHECK(relChannelMaxDelta(ref1024.giRegionMeans.ceiling, ref2048.giRegionMeans.ceiling) < 0.01);

  // Off-screen red wall still bleeds strongly onto the tall white box; green wall bleeds onto the short box.
  CHECK(off1024.giRegionMeans.redWallPixels == 0);
  CHECK(off1024.giRegionMeans.tallBoxRedFace.x > off1024.giRegionMeans.tallBoxRedFace.y * 1.15);
  CHECK(ref1024.giRegionMeans.shortBoxGreenFace.y > ref1024.giRegionMeans.shortBoxGreenFace.x * 1.05);
}

TEST_CASE("Spec 0278 R3: Cornell fixed-point attribution (16-axis ROMA vs 16-dir DDA vs 128-ray DDA vs triangle ref)",
          "[renderer][diffuse_gi_oracle]") {
  const CornellScene scene = makeCanonicalCornellScene(0.05);
  const FixedPointAttributionStats st = runCornellFixedPointAttribution(scene, 128, 20261220u);
  INFO("Cornell thin-partition attribution (n=" << st.sampleCount << "): roma16=" << st.roma16MeanLum
       << " dda16=" << st.dda16MeanLum << " dda128=" << st.dda128MeanLum << " stratCos4f=" << st.stratCos4fMeanLum
       << " ref=" << st.refMeanLum
       << " roma-dda16 P50/P95/P99=" << st.romaVsDda16PosP50 << "/" << st.romaVsDda16PosP95 << "/" << st.romaVsDda16PosP99
       << " dda16-128 P50/P95/P99=" << st.dda16Vs128PosP50 << "/" << st.dda16Vs128PosP95 << "/" << st.dda16Vs128PosP99
       << " strat4f-128 P95/P99=" << st.stratCos4fVs128PosP95 << "/" << st.stratCos4fVs128PosP99
       << " roma-ref P95=" << st.romaVsRefPosP95 << " dda128-ref P95=" << st.dda128VsRefPosP95);
  CHECK(st.sampleCount >= 100);
  CHECK(st.refMeanLum > 0.05);
  CHECK(std::isfinite(st.romaVsDda16PosP99));
  CHECK(std::isfinite(st.dda16Vs128PosP99));
  CHECK(std::abs(st.dda128MeanLum - st.refMeanLum) / std::max(st.refMeanLum, 1e-4) < 0.25);
  // Spec 0280 R3: 4-frame R2 stratified 4x4 cosine BOM-DDA slashes localized-emitter P95 angular error by >= 65%.
  CHECK(st.stratCos4fVs128PosP95 <= st.dda16Vs128PosP95 * 0.35);
  CHECK(std::abs(st.stratCos4fMeanLum - st.dda128MeanLum) / std::max(st.dda128MeanLum, 1e-4) < 0.10);
}
