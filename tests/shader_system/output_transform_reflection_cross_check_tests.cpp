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
  const char* vertexDirectory;
  const char* vertexStem;
  const char* fragmentDirectory;
  const char* fragmentStem;
  std::uint32_t vertexPushBytes = 4;
  std::uint32_t fragmentPushBytes = 4;
  bool lookLut = false;
  std::size_t expectedSpecConstantCount = 1;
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
      ShaderVariant{"unorm", ATLANTIS_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "output_transform_unorm",
                    ATLANTIS_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "output_transform_unorm", 32, 32, false, 2},
      ShaderVariant{"srgb", ATLANTIS_OUTPUT_TRANSFORM_SRGB_SHADER_DIR, "output_transform_srgb",
                    ATLANTIS_OUTPUT_TRANSFORM_SRGB_SHADER_DIR, "output_transform_srgb", 32, 32, false, 2},
      ShaderVariant{"shadow_grade", ATLANTIS_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "output_transform_unorm",
                    ATLANTIS_OUTPUT_TRANSFORM_SHADER_DIR, "output_transform_shadow_grade", 32, 44, false, 2},
      ShaderVariant{"look_lut", ATLANTIS_OUTPUT_TRANSFORM_UNORM_SHADER_DIR, "output_transform_unorm",
                    ATLANTIS_OUTPUT_TRANSFORM_SHADER_DIR, "output_transform_look_lut", 32, 48, true, 3},
  };

  const std::vector<DescriptorBinding> vertexContract = contractForStage(ShaderStage::Vertex);
  const std::vector<DescriptorBinding> fragmentContract = contractForStage(ShaderStage::Fragment);
  REQUIRE(vertexContract.empty());
  REQUIRE(fragmentContract.size() == 1);

  for (const ShaderVariant& variant : variants) {
    DYNAMIC_SECTION(variant.name) {
      auto vertexResult = loadReflectionMetadata(std::string(variant.vertexDirectory) + "/" + variant.vertexStem +
                                                 ".vert.refl.json");
      REQUIRE(vertexResult.isOk());
      CHECK(vertexResult.value().stage == ShaderStage::Vertex);
      const std::vector<PushConstantRange> expectedVertexPushConstants = {
          PushConstantRange{.offsetBytes = 0, .sizeBytes = variant.vertexPushBytes, .stage = ShaderStage::Vertex}};
      CHECK(vertexResult.value().pushConstantRanges == expectedVertexPushConstants);
      CHECK(validateDescriptorContract(vertexResult.value(), vertexContract).isOk());

      auto fragmentResult = loadReflectionMetadata(std::string(variant.fragmentDirectory) + "/" + variant.fragmentStem +
                                                   ".frag.refl.json");
      REQUIRE(fragmentResult.isOk());
      CHECK(fragmentResult.value().stage == ShaderStage::Fragment);
      const std::vector<PushConstantRange> expectedFragmentPushConstants = {
          PushConstantRange{.offsetBytes = 0, .sizeBytes = variant.fragmentPushBytes, .stage = ShaderStage::Fragment}};
      CHECK(fragmentResult.value().pushConstantRanges == expectedFragmentPushConstants);
      CHECK(fragmentResult.value().specializationConstants.size() == variant.expectedSpecConstantCount);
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
