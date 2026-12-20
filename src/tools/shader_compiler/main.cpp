// Atlantis Tools: atlantis_shader_compiler CLI entry point.
// Supports pair mode (--vertex-entry + --fragment-entry) and fragment-only
// variant mode (--vertex-reflection + --fragment-entry), repeatable --define=,
// and either legacy --expected-contract= or explicit data-driven contract flags
// (--uniform-stages, --sampler-count, --vertex-push-bytes, --fragment-push-bytes).

#include <charconv>
#include <cstdint>
#include <iostream>
#include <optional>
#include <string>
#include <string_view>

#include "compile_and_validate.h"

namespace {

[[nodiscard]] std::optional<std::string> valueAfterEquals(std::string_view arg, std::string_view flag) {
  if (arg.substr(0, flag.size()) != flag) return std::nullopt;
  return std::string(arg.substr(flag.size()));
}

[[nodiscard]] std::optional<std::uint32_t> parseUint32(std::string_view text) {
  if (text.empty()) return std::nullopt;
  std::uint32_t value = 0;
  const auto [ptr, ec] = std::from_chars(text.data(), text.data() + text.size(), value);
  if (ec != std::errc{} || ptr != text.data() + text.size()) return std::nullopt;
  return value;
}

[[nodiscard]] std::optional<atlantis::tools::shader_compiler::UniformStages> parseUniformStages(
    std::string_view text) {
  using atlantis::tools::shader_compiler::UniformStages;
  if (text == "none") return UniformStages::None;
  if (text == "vertex") return UniformStages::Vertex;
  if (text == "fragment") return UniformStages::Fragment;
  if (text == "vertex+fragment") return UniformStages::VertexAndFragment;
  return std::nullopt;
}

}  // namespace

int main(int argc, char** argv) {
  using atlantis::tools::shader_compiler::CompileAndValidateRequest;
  using atlantis::tools::shader_compiler::ExplicitShaderContract;

  CompileAndValidateRequest request;
  ExplicitShaderContract explicitContract{};
  bool sawAllRequiredFlags = true;
  bool sawSlangcPath = false, sawSpirvValPath = false, sawSource = false, sawVertexEntry = false,
       sawVertexReflection = false, sawFragmentEntry = false, sawFragmentReflection = false, sawOutputDir = false,
       sawExpectedContract = false, sawExplicitContract = false, sawStamp = false;

  for (int i = 1; i < argc; ++i) {
    const std::string_view arg = argv[i];
    if (auto slangcPathValue = valueAfterEquals(arg, "--slangc-path=")) {
      request.slangcPath = *slangcPathValue;
      sawSlangcPath = true;
    } else if (auto spirvValPathValue = valueAfterEquals(arg, "--spirv-val-path=")) {
      request.spirvValPath = *spirvValPathValue;
      sawSpirvValPath = true;
    } else if (auto sourceValue = valueAfterEquals(arg, "--source=")) {
      request.sourcePath = *sourceValue;
      sawSource = true;
    } else if (auto vertexEntryValue = valueAfterEquals(arg, "--vertex-entry=")) {
      request.vertexEntry = *vertexEntryValue;
      sawVertexEntry = true;
    } else if (auto vertexReflectionValue = valueAfterEquals(arg, "--vertex-reflection=")) {
      request.vertexReflectionPath = *vertexReflectionValue;
      sawVertexReflection = true;
    } else if (auto fragmentEntryValue = valueAfterEquals(arg, "--fragment-entry=")) {
      request.fragmentEntry = *fragmentEntryValue;
      sawFragmentEntry = true;
    } else if (auto fragmentReflectionValue = valueAfterEquals(arg, "--fragment-reflection=")) {
      request.fragmentReflectionPath = *fragmentReflectionValue;
      sawFragmentReflection = true;
    } else if (auto outputDirValue = valueAfterEquals(arg, "--output-dir=")) {
      request.outputDir = *outputDirValue;
      sawOutputDir = true;
    } else if (auto expectedContractValue = valueAfterEquals(arg, "--expected-contract=")) {
      request.expectedContract = *expectedContractValue;
      sawExpectedContract = true;
    } else if (auto defineValue = valueAfterEquals(arg, "--define=")) {
      if (defineValue->empty()) {
        std::cerr << "atlantis_shader_compiler: empty --define value\n";
        sawAllRequiredFlags = false;
      } else {
        request.defines.push_back(std::move(*defineValue));
      }
    } else if (auto uniformStagesValue = valueAfterEquals(arg, "--uniform-stages=")) {
      const auto parsed = parseUniformStages(*uniformStagesValue);
      if (!parsed.has_value()) {
        std::cerr << "atlantis_shader_compiler: invalid --uniform-stages value: " << *uniformStagesValue << "\n";
        sawAllRequiredFlags = false;
      } else {
        explicitContract.uniformStages = *parsed;
        sawExplicitContract = true;
      }
    } else if (auto samplerCountValue = valueAfterEquals(arg, "--sampler-count=")) {
      const auto parsed = parseUint32(*samplerCountValue);
      if (!parsed.has_value()) {
        std::cerr << "atlantis_shader_compiler: invalid --sampler-count value: " << *samplerCountValue << "\n";
        sawAllRequiredFlags = false;
      } else {
        explicitContract.samplerCount = *parsed;
        sawExplicitContract = true;
      }
    } else if (auto vertexPushValue = valueAfterEquals(arg, "--vertex-push-bytes=")) {
      const auto parsed = parseUint32(*vertexPushValue);
      if (!parsed.has_value()) {
        std::cerr << "atlantis_shader_compiler: invalid --vertex-push-bytes value: " << *vertexPushValue << "\n";
        sawAllRequiredFlags = false;
      } else {
        explicitContract.vertexPushConstantBytes = *parsed;
        sawExplicitContract = true;
      }
    } else if (auto fragmentPushValue = valueAfterEquals(arg, "--fragment-push-bytes=")) {
      const auto parsed = parseUint32(*fragmentPushValue);
      if (!parsed.has_value()) {
        std::cerr << "atlantis_shader_compiler: invalid --fragment-push-bytes value: " << *fragmentPushValue << "\n";
        sawAllRequiredFlags = false;
      } else {
        explicitContract.fragmentPushConstantBytes = *parsed;
        explicitContract.validateFragmentPushConstants = true;
        sawExplicitContract = true;
      }
    } else if (arg == "--vertex-storage-buffer") {
      explicitContract.hasVertexStorageBuffer = true;
      sawExplicitContract = true;
    } else if (auto stampValue = valueAfterEquals(arg, "--stamp=")) {
      request.stampPath = *stampValue;
      sawStamp = true;
    } else {
      std::cerr << "atlantis_shader_compiler: unrecognized argument: " << arg << "\n";
      sawAllRequiredFlags = false;
    }
  }

  if (sawExplicitContract) request.explicitContract = explicitContract;

  const bool validVertexMode = (sawVertexEntry != sawVertexReflection);
  const bool validFragmentMode = (sawFragmentEntry != sawFragmentReflection);
  const bool validStageCombo = !(sawVertexReflection && sawFragmentReflection);
  const bool validContractMode = (sawExpectedContract != sawExplicitContract);
  sawAllRequiredFlags = sawAllRequiredFlags && sawSlangcPath && sawSpirvValPath && sawSource && validVertexMode &&
                        validFragmentMode && validStageCombo && sawOutputDir && validContractMode && sawStamp;
  if (!sawAllRequiredFlags) {
    std::cerr << "usage: atlantis_shader_compiler --slangc-path=<path> --spirv-val-path=<path> --source=<path> "
                 "(--vertex-entry=<name> | --vertex-reflection=<path>) "
                 "(--fragment-entry=<name> | --fragment-reflection=<path>) --output-dir=<dir> "
                 "(--expected-contract=<name> | --uniform-stages=<none|vertex|fragment|vertex+fragment> "
                 "--sampler-count=<N> [--vertex-push-bytes=<N>] [--fragment-push-bytes=<N>]) "
                 "[--define=<NAME[=VALUE]>]... --stamp=<path>\n";
    return 1;
  }

  return atlantis::tools::shader_compiler::compileAndValidate(request);
}
