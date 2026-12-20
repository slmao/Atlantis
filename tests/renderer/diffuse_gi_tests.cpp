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
  CHECK(cornell128.surfaceAtlasBytes() == 139264U); // 0.133 MiB

  const std::uint64_t est1080p = estimateProbeWorldBudgetBytes({1920, 1080}, cornell128);
  CHECK(est1080p < kDeferredGiBudget);  // Must fit comfortably inside 26 MiB ceiling.

  RenderPipelineShaderSet shaders{};
  shaders.computeArtifacts.emplace("diffuse_gi/roma_rotate", "diffuse_gi/diffuse_gi_roma_rotate.comp.spv");
  REQUIRE(shaders.findComputeArtifact("diffuse_gi/roma_rotate") != nullptr);
  CHECK(shaders.findComputeArtifact("missing") == nullptr);
}
