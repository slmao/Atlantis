#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/renderer/scene_render_pipeline.h>

#include <catch2/catch_test_macros.hpp>

using namespace atlantis::renderer;

TEST_CASE("Spec 0260 R1/R5: DiffuseGiMode defaults, GPU struct layouts, and 26 MiB budget",
          "[renderer][diffuse_gi]") {
  ViewEffectsSettings defaults{};
  CHECK(defaults.diffuseGiMode == DiffuseGiMode::Legacy);
  CHECK_FALSE(defaults.screenSpaceDiffuseGi);

  ProbeWorldGiResources empty{};
  CHECK_FALSE(empty.ready());
  CHECK(empty.bytes == 0);

  WorldProbeGridConfig cornell128{};
  CHECK(cornell128.totalSlots() == 1331U);
  CHECK(cornell128.wordsPerColumn() == 4U);
  CHECK(cornell128.bomBytes() == 262144U);          // 0.250 MiB
  CHECK(cornell128.romaBytes() == 4194304U);        // 4.000 MiB
  CHECK(cornell128.probeBufferBytes() == 766656U);  // 0.731 MiB single, 1.462 MiB double
  CHECK(cornell128.surfaceAtlasBytes() == 262144U);  // 0.250 MiB (up to 32 faces @ 32x32)

  const std::uint64_t est1080p = estimateProbeWorldBudgetBytes({1920, 1080}, cornell128);
  CHECK(est1080p < kDeferredGiBudget);  // Must fit comfortably inside 26 MiB ceiling.

  // Spec 0263 / Spec 0269: Screen Probe anchor/params sizes (2 ping-pong + 1 filtered) and 1080p budget (< 26 MiB).
  static_assert(sizeof(ScreenProbeAnchorGpu) == 48);
  static_assert(sizeof(ScreenProbeParamsGpu) == 224);
  const std::uint64_t estHybrid1080p = estimateProbeWorldBudgetBytes({1920, 1080}, cornell128, true);
  CHECK(estHybrid1080p - est1080p == 3ULL * 120ULL * 68ULL * 48ULL + 224ULL);
  CHECK(estHybrid1080p < kDeferredGiBudget);

  // Spec 0265 / Spec 0269: Bistro 96^3 & 128^3 1080p ProbeHybrid fit far under 26 MiB without standalone compose target.
  static_assert(sizeof(SurfaceVoxelStaticGpu) == 16);
  static_assert(sizeof(RomaRotatePush) == 32);
  static_assert(sizeof(WorldProbeParamsGpu) == 192);
  const WorldProbeGridConfig bistro96 = WorldProbeGridConfig::bistroLocal96();
  CHECK(bistro96.useSurfaceCache);
  CHECK(bistro96.totalSlots() == 2048U);
  CHECK(bistro96.bomBytes() == 110592U);            // 0.105 MiB
  CHECK(bistro96.romaBytes() == 1769472U);          // 1.688 MiB
  CHECK(bistro96.columnOffsetsBytes() == 36864U);   // 0.035 MiB
  CHECK(bistro96.surfaceStaticBytes() == 2097152U); // 2.000 MiB
  CHECK(bistro96.surfaceLitBytes() == 524288U);     // 0.500 MiB
  const std::uint64_t estBistroHybrid96 = estimateProbeWorldBudgetBytes({1920, 1080}, bistro96, true);
  CHECK(estBistroHybrid96 < 10ULL * 1024ULL * 1024ULL);

  const WorldProbeGridConfig bistro128 = WorldProbeGridConfig::bistroLocal128();
  CHECK(bistro128.useSurfaceCache);
  CHECK(bistro128.romaResolution == 128U);
  CHECK(bistro128.totalSlots() == 2048U);
  CHECK(bistro128.maxSurfaceRecords == 196608U);
  const std::uint64_t estBistroHybrid128 = estimateProbeWorldBudgetBytes({1920, 1080}, bistro128, true);
  CHECK(estBistroHybrid128 < 14ULL * 1024ULL * 1024ULL);
  CHECK(estBistroHybrid128 < kDeferredGiBudget);

  // Spec 0284 / ADR 0321: Far 64^3 cascade (64x32x64 m) adds ~4.05 MiB -> 1080p ProbeHybrid < 16 MiB (< 26 MiB),
  // and passing nullptr keeps small-scene / single-cascade overhead at exact 0 B.
  const WorldProbeGridConfig bistroFar = WorldProbeGridConfig::bistroFar64();
  CHECK(bistroFar.useSurfaceCache);
  CHECK(bistroFar.romaResolution == 64U);
  CHECK(bistroFar.totalSlots() == 2048U);
  CHECK(bistroFar.spacing == 4.0f);
  CHECK(bistroFar.bomBytes() == 32768U);              // 32 KiB
  CHECK(bistroFar.romaBytes() == 524288U);            // 512 KiB
  CHECK(bistroFar.columnOffsetsBytes() == 16384U);    // 16 KiB
  CHECK(bistroFar.surfaceStaticBytes() == 1048576U);  // 1.00 MiB
  CHECK(bistroFar.surfaceLitBytes() == 262144U);      // 0.25 MiB
  const std::uint64_t estTwoCascade1080p = estimateProbeWorldBudgetBytes({1920, 1080}, bistro128, true, &bistroFar);
  const std::uint64_t farDeltaBytes = estTwoCascade1080p - estBistroHybrid128;
  CHECK(farDeltaBytes == 4244864ULL);  // exact 4.048 MiB
  CHECK(estTwoCascade1080p < 16ULL * 1024ULL * 1024ULL);
  CHECK(estTwoCascade1080p < kDeferredGiBudget);
  CHECK(estimateProbeWorldBudgetBytes({1920, 1080}, bistro128, true, nullptr) == estBistroHybrid128);

  // Spec 0290 / ADR 0326 + Spec 0301 / ADR 0336: Wave 10A/10B persistent Surfel GI structs & 1080p budget (< 18.5 MiB).
  static_assert(sizeof(SurfelGpu) == 64);
  static_assert(sizeof(SurfelParamsGpu) == 256);
  static_assert(sizeof(SurfelPrefixPush) == 4);
  const std::uint64_t estSurfelNear1080p = estimateProbeWorldBudgetBytes({1920, 1080}, bistro128, false, nullptr, true);
  const std::uint64_t estSurfelTwoCascade1080p =
      estimateProbeWorldBudgetBytes({1920, 1080}, bistro128, false, &bistroFar, true);
  CHECK(estSurfelNear1080p < 15ULL * 1024ULL * 1024ULL);
  CHECK(estSurfelTwoCascade1080p < 18944ULL * 1024ULL);  // 18.5 MiB
  CHECK(estSurfelTwoCascade1080p < kDeferredGiBudget);
  CHECK(estSurfelTwoCascade1080p - estSurfelNear1080p == farDeltaBytes);

  // Spec 0270 R2/R3: signed int8x3 scroll-shift packing & multi-bounce beta default (0 B extra VRAM).
  CHECK(empty.multiBounceBeta == 0.5f);
  const std::uint32_t packedPos = 3U | packProbeScrollShift({3, -1, 2});
  CHECK((packedPos & 3U) == 3U);
  CHECK(unpackProbeScrollShift(packedPos) == std::array<std::int32_t, 3>{3, -1, 2});
  const std::uint32_t packedNeg = 2U | packProbeScrollShift({-15, 0, -127});
  CHECK(unpackProbeScrollShift(packedNeg) == std::array<std::int32_t, 3>{-15, 0, -127});

  RenderPipelineShaderSet shaders{};
  shaders.computeArtifacts.emplace("diffuse_gi/roma_rotate", "diffuse_gi/diffuse_gi_roma_rotate.comp.spv");
  shaders.computeArtifacts.emplace("diffuse_gi/screen_probe_update",
                                   "diffuse_gi/diffuse_gi_screen_probe_update.comp.spv");
  REQUIRE(shaders.findComputeArtifact("diffuse_gi/roma_rotate") != nullptr);
  REQUIRE(shaders.findComputeArtifact("diffuse_gi/screen_probe_update") != nullptr);
  CHECK(shaders.findComputeArtifact("missing") == nullptr);
}
