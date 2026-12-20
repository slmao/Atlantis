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

  // Spec 0263 R1/R2: Screen Probe anchor/params sizes and ProbeHybrid 1080p budget (< 26 MiB).
  static_assert(sizeof(ScreenProbeAnchorGpu) == 48);
  static_assert(sizeof(ScreenProbeParamsGpu) == 224);
  const std::uint64_t estHybrid1080p = estimateProbeWorldBudgetBytes({1920, 1080}, cornell128, true);
  CHECK(estHybrid1080p - est1080p == 2ULL * 120ULL * 68ULL * 48ULL + 224ULL);
  CHECK(estHybrid1080p < kDeferredGiBudget);

  // Spec 0265 R1/R4: SurfaceVoxelStaticGpu (16 B), RomaRotatePush (32 B), and Bistro 96^3 1080p ProbeHybrid < 26 MiB.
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
  const std::uint64_t estBistroHybrid = estimateProbeWorldBudgetBytes({1920, 1080}, bistro96, true);
  CHECK(estBistroHybrid < kDeferredGiBudget);

  RenderPipelineShaderSet shaders{};
  shaders.computeArtifacts.emplace("diffuse_gi/roma_rotate", "diffuse_gi/diffuse_gi_roma_rotate.comp.spv");
  shaders.computeArtifacts.emplace("diffuse_gi/screen_probe_update",
                                   "diffuse_gi/diffuse_gi_screen_probe_update.comp.spv");
  REQUIRE(shaders.findComputeArtifact("diffuse_gi/roma_rotate") != nullptr);
  REQUIRE(shaders.findComputeArtifact("diffuse_gi/screen_probe_update") != nullptr);
  CHECK(shaders.findComputeArtifact("missing") == nullptr);
}
