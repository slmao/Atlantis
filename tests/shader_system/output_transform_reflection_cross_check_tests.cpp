// Plan 0024 Milestone 8 (ADR-0068 D-10): both output-transform shader
// variants' real Slang reflection, transformed into Atlantis's own
// schema by the production shader build, is cross-checked against the
// shared C++ descriptor contract. GPU-independent: shader compilation
// is a build dependency; the test itself only reads reflection files.

#include <atlantis/shader_system/descriptor_contract.h>
#include <atlantis/shader_system/reflection_loader.h>
#include <atlantis/shader_system/reflection_metadata.h>

#include <algorithm>
#include <array>
#include <iterator>
#include <string>
#include <vector>

#include <catch2/catch_test_macros.hpp>

using atlantis::shader_system::DescriptorBinding;
using atlantis::shader_system::loadReflectionMetadata;
using atlantis::shader_system::outputTransformExpectedDescriptorContract;
using atlantis::shader_system::PushConstantRange;
using atlantis::shader_system::ShaderStage;
using atlantis::shader_system::validateDescriptorContract;

namespace {

struct ShaderVariant {
  const char* name;
  const char* outputDirectory;
  const char* artifactStem;
  std::uint32_t pushBytes = 4;
  bool lookLut = false;
};

[[nodiscard]] std::vector<DescriptorBinding> contractForStage(ShaderStage stage) {
  const std::vector<DescriptorBinding> fullContract = outputTransformExpectedDescriptorContract();
  std::vector<DescriptorBinding> scopedContract;
  std::copy_if(fullContract.begin(), fullContract.end(), std::back_inserter(scopedContract),
               [stage](const DescriptorBinding& binding) { return binding.stage == stage; });
  return scopedContract;
}

}  // namespace

TEST_CASE("All output-transform variants' real reflection matches the shared C++ descriptor contract",
          "[shader_system][output_transform][reflection]") {
  const std::array variants = {
      ShaderVariant{"unorm", ATLANTIS_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "output_transform_unorm"},
      ShaderVariant{"srgb", ATLANTIS_OUTPUT_TRANSFORM_SRGB_SHADER_DIR, "output_transform_srgb"},
      ShaderVariant{"graded unorm", ATLANTIS_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "shadow_grade_unorm", 16},
      ShaderVariant{"graded srgb", ATLANTIS_OUTPUT_TRANSFORM_SRGB_SHADER_DIR, "shadow_grade_srgb", 16},
      ShaderVariant{"LUT unorm", ATLANTIS_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "look_lut_unorm", 8, true},
      ShaderVariant{"LUT srgb", ATLANTIS_OUTPUT_TRANSFORM_SRGB_SHADER_DIR, "look_lut_srgb", 8, true},
      ShaderVariant{"graded LUT unorm", ATLANTIS_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "shadow_look_lut_unorm", 20, true},
      ShaderVariant{"graded LUT srgb", ATLANTIS_OUTPUT_TRANSFORM_SRGB_SHADER_DIR, "shadow_look_lut_srgb", 20, true},
  };

  const std::vector<DescriptorBinding> vertexContract = contractForStage(ShaderStage::Vertex);
  const std::vector<DescriptorBinding> fragmentContract = contractForStage(ShaderStage::Fragment);
  REQUIRE(vertexContract.empty());
  REQUIRE(fragmentContract.size() == 1);

  for (const ShaderVariant& variant : variants) {
    DYNAMIC_SECTION(variant.name) {
      const std::string shaderDirectory = variant.outputDirectory;
      auto vertexResult = loadReflectionMetadata(shaderDirectory + "/" + variant.artifactStem + ".vert.refl.json");
      REQUIRE(vertexResult.isOk());
      CHECK(vertexResult.value().stage == ShaderStage::Vertex);
      // Plan 0031 (ADR-0075 Decision 8): a real, stray, unread 4-byte
      // entry -- confirmed by a real slangc compile, not a guess; see
      // compile_and_validate.cpp's own identical expectation.
      const std::vector<PushConstantRange> expectedVertexPushConstants = {
          PushConstantRange{.offsetBytes = 0, .sizeBytes = variant.pushBytes, .stage = ShaderStage::Vertex}};
      CHECK(vertexResult.value().pushConstantRanges == expectedVertexPushConstants);
      CHECK(validateDescriptorContract(vertexResult.value(), vertexContract).isOk());

      auto fragmentResult =
          loadReflectionMetadata(shaderDirectory + "/" + variant.artifactStem + ".frag.refl.json");
      REQUIRE(fragmentResult.isOk());
      CHECK(fragmentResult.value().stage == ShaderStage::Fragment);
      // The real, genuinely-used entry -- fragmentMain reads
      // exposurePushConstants.exposureMultiplier.
      const std::vector<PushConstantRange> expectedFragmentPushConstants = {
          PushConstantRange{.offsetBytes = 0, .sizeBytes = variant.pushBytes, .stage = ShaderStage::Fragment}};
      CHECK(fragmentResult.value().pushConstantRanges == expectedFragmentPushConstants);
      auto expectedBindings = fragmentContract;
      if (variant.lookLut) {
        auto lut = expectedBindings.front();
        lut.binding = 1;
        expectedBindings.push_back(lut);
      }
      CHECK(validateDescriptorContract(fragmentResult.value(), expectedBindings).isOk());
    }
  }
}
