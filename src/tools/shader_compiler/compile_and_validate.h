#pragma once

#include <cstdint>
#include <filesystem>
#include <optional>
#include <string>
#include <vector>

namespace atlantis::tools::shader_compiler {

// Spec 0197 / ADR 0238 D2: explicit data-driven shader contract, avoiding
// C++ edits in compile_and_validate.cpp for every new shader or variant.
enum class UniformStages {
  None,
  Vertex,
  Fragment,
  VertexAndFragment,
};

struct ExplicitShaderContract {
  UniformStages uniformStages = UniformStages::None;
  std::uint32_t samplerCount = 0;
  std::uint32_t vertexPushConstantBytes = 0;
  std::uint32_t fragmentPushConstantBytes = 0;
  bool validateFragmentPushConstants = false;
  bool hasVertexStorageBuffer = false;
};

// One shader pair (vertexEntry + fragmentEntry), fragment-only variant
// (vertexReflectionPath + fragmentEntry, Spec 0197 / ADR 0238 D2), or
// vertex-only variant (vertexEntry + fragmentReflectionPath, Spec 0247 / ADR 0288 D3).
struct CompileAndValidateRequest {
  std::filesystem::path slangcPath;
  std::filesystem::path spirvValPath;
  std::filesystem::path sourcePath;
  std::string vertexEntry;
  std::filesystem::path vertexReflectionPath;    // Non-empty => fragment-only variant mode.
  std::string fragmentEntry;
  std::filesystem::path fragmentReflectionPath;  // Non-empty => vertex-only variant mode.
  std::filesystem::path outputDir;
  std::string expectedContract;  // Legacy named contract; ignored when explicitContract is set.
  std::optional<ExplicitShaderContract> explicitContract;
  std::vector<std::string> defines;  // Forwarded to slangc as -D <entry>.
  std::filesystem::path stampPath;
};

[[nodiscard]] int compileAndValidate(const CompileAndValidateRequest& request);

}  // namespace atlantis::tools::shader_compiler
