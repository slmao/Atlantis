#include "compile_and_validate.h"

#include <algorithm>
#include <array>
#include <chrono>
#include <cstdint>
#include <fstream>
#include <iostream>
#include <optional>
#include <string_view>
#include <utility>
#include <vector>

#include <atlantis/shader_system/command_line.h>
#include <atlantis/shader_system/descriptor_contract.h>
#include <atlantis/shader_system/reflection_loader.h>
#include <atlantis/shader_system/reflection_metadata.h>
#include <atlantis/shader_system/slang_json_transform.h>
#include <atlantis/shader_system/version_provenance.h>

#include "process_launch.h"

#define WIN32_LEAN_AND_MEAN
#include <windows.h>

namespace atlantis::tools::shader_compiler {

namespace {

using atlantis::shader_system::buildSlangcArgv;
using atlantis::shader_system::buildSpirvValArgv;
using atlantis::shader_system::DescriptorBinding;
using atlantis::shader_system::litTexturedExpectedDescriptorContract;
using atlantis::shader_system::minimalRendererExpectedDescriptorContract;
using atlantis::shader_system::outputTransformExpectedDescriptorContract;
using atlantis::shader_system::bloomCompositeExpectedDescriptorContract;
using atlantis::shader_system::editorUiExpectedDescriptorContract;
using atlantis::shader_system::bloomDownsampleExpectedDescriptorContract;
using atlantis::shader_system::bloomUpsampleExpectedDescriptorContract;
using atlantis::shader_system::pbrClearcoatIblExpectedDescriptorContract;
using atlantis::shader_system::pbrClearcoatIblNormalMapExpectedDescriptorContract;
using atlantis::shader_system::pbrDirectLitExpectedDescriptorContract;
using atlantis::shader_system::pbrDirectLitNormalMapExpectedDescriptorContract;
using atlantis::shader_system::pbrIblExpectedDescriptorContract;
using atlantis::shader_system::pbrIblNormalMapExpectedDescriptorContract;
using atlantis::shader_system::pbrSheenIblExpectedDescriptorContract;
using atlantis::shader_system::pbrSheenIblNormalMapExpectedDescriptorContract;
using atlantis::shader_system::pbrAnisotropicIblExpectedDescriptorContract;
using atlantis::shader_system::pbrAnisotropicIblNormalMapExpectedDescriptorContract;
using atlantis::shader_system::selectionMaskExpectedDescriptorContract;
using atlantis::shader_system::selectionOutlineExpectedDescriptorContract;
using atlantis::shader_system::shadowCastExpectedDescriptorContract;
using atlantis::shader_system::viewportOverlayExpectedDescriptorContract;
using atlantis::shader_system::skyExpectedDescriptorContract;
using atlantis::shader_system::PushConstantRange;
using atlantis::shader_system::texturedMaterialExpectedDescriptorContract;
using atlantis::shader_system::loadReflectionMetadata;
using atlantis::shader_system::ReflectionMetadata;
using atlantis::shader_system::saveReflectionMetadata;
using atlantis::shader_system::ShaderStage;
using atlantis::shader_system::SlangCompileRequest;
using atlantis::shader_system::SlangShaderStageArg;
using atlantis::shader_system::transformSlangReflectionJson;
using atlantis::shader_system::validateDescriptorContract;

// One compiled stage's own temp-directory artifacts, tracked together
// so the cross-stage check (step 12) and the publish transaction (step
// 14) can reference both stages uniformly.
struct StageResult {
  std::filesystem::path tempSpirvPath;
  ReflectionMetadata metadata;
};

void logDiagnostics(const std::string& toolLabel, const std::string& diagnostics) {
  std::cerr << "atlantis_shader_compiler: " << toolLabel << " diagnostics:\n" << diagnostics << "\n";
}

[[nodiscard]] std::filesystem::path createUniqueTempDir(const std::filesystem::path& outputDir,
                                                         const std::string& name) {
  const auto pid = GetCurrentProcessId();
  const auto counter = std::chrono::high_resolution_clock::now().time_since_epoch().count();
  std::filesystem::path tempDir =
      outputDir / (".tmp-" + name + "-" + std::to_string(pid) + "-" + std::to_string(counter));
  std::error_code createError;
  std::filesystem::create_directories(tempDir, createError);
  return tempDir;
}

// Steps 1-6, 13 for ONE stage: compile via slangc, transform Slang's raw
// reflection JSON into Atlantis's own schema, spirv-val the result.
// Returns std::nullopt (having already logged diagnostics) on any
// failure -- the caller does not need its own separate error logging
// for this stage.
[[nodiscard]] std::optional<StageResult> compileStage(const CompileAndValidateRequest& request,
                                                        const std::filesystem::path& tempDir,
                                                        const std::string& entryPointName, ShaderStage stage,
                                                        const std::string& sdkProvenance) {
  const std::string stageFileTag =
      stage == ShaderStage::Vertex ? "vert" : (stage == ShaderStage::Fragment ? "frag" : "comp");
  const SlangShaderStageArg stageArg =
      stage == ShaderStage::Vertex
          ? SlangShaderStageArg::Vertex
          : (stage == ShaderStage::Fragment ? SlangShaderStageArg::Fragment : SlangShaderStageArg::Compute);

  SlangCompileRequest compileRequest;
  compileRequest.sourcePath = request.sourcePath;
  compileRequest.entryPointName = entryPointName;
  compileRequest.stage = stageArg;
  compileRequest.spirvOutputPath = tempDir / (stageFileTag + ".spv");
  compileRequest.reflectionJsonOutputPath = tempDir / (stageFileTag + ".slang_raw.json");
  compileRequest.defines = request.defines;

  const auto argv = buildSlangcArgv(request.slangcPath, compileRequest);
  auto launchResult = launchProcess(request.slangcPath, argv);
  if (launchResult.isErr()) {
    std::cerr << "atlantis_shader_compiler: failed to launch slangc for entry point '" << entryPointName << "'\n";
    return std::nullopt;
  }
  if (launchResult.value().exitCode != 0) {
    logDiagnostics("slangc (" + entryPointName + ")", launchResult.value().diagnostics);
    return std::nullopt;
  }

  auto transformResult = transformSlangReflectionJson(compileRequest.reflectionJsonOutputPath, entryPointName, stage,
                                                        sdkProvenance);
  if (transformResult.isErr()) {
    std::cerr << "atlantis_shader_compiler: failed to transform Slang reflection JSON for entry point '"
              << entryPointName << "'\n";
    return std::nullopt;
  }

  const auto spirvValArgv = buildSpirvValArgv(request.spirvValPath, compileRequest.spirvOutputPath);
  auto spirvValResult = launchProcess(request.spirvValPath, spirvValArgv);
  if (spirvValResult.isErr()) {
    std::cerr << "atlantis_shader_compiler: failed to launch spirv-val for entry point '" << entryPointName << "'\n";
    return std::nullopt;
  }
  if (spirvValResult.value().exitCode != 0) {
    logDiagnostics("spirv-val (" + entryPointName + ")", spirvValResult.value().diagnostics);
    return std::nullopt;
  }

  return StageResult{compileRequest.spirvOutputPath, std::move(transformResult.value())};
}

// Step 7: descriptor-contract validation, scoped per stage. The fixed
// contract -- minimalRendererExpectedDescriptorContract() or, for a
// shader pair whose CMake declaration names the textured contract
// (Spec 0016/D6/D7), texturedMaterialExpectedDescriptorContract() -- is
// a PIPELINE-level expectation, not an independent per-stage one -- a
// real captured fragment-stage reflection (Plan 0008 Section 3's own
// module-level-parameters-vs-entry-point-bindings-used filtering rule)
// correctly has ZERO descriptor bindings for a shader that never
// references the camera uniform in that stage. Validating the FULL
// fixed contract against each stage independently would therefore
// always fail for a stage that legitimately declares fewer bindings.
// The fix is narrow: filter `expected` down to just the entries whose
// own `.stage` matches the stage being validated before comparing.
[[nodiscard]] bool validateDescriptorContractForStage(const ReflectionMetadata& metadata, ShaderStage stage,
                                                        std::string_view requestedContract) {
  if (requestedContract.starts_with("ssgi:")) requestedContract.remove_prefix(5);
  constexpr std::string_view passthrough = "deferred-passthrough:";
  if (requestedContract.starts_with(passthrough)) requestedContract.remove_prefix(passthrough.size());
  constexpr std::string_view screenAoPrefix = "screen-ao:";
  const bool screenAo = requestedContract.starts_with(screenAoPrefix);
  if (screenAo) requestedContract.remove_prefix(screenAoPrefix.size());
  constexpr std::string_view localShadowPrefix = "local-shadow:";
  const bool localShadow = requestedContract.starts_with(localShadowPrefix);
  if (localShadow) requestedContract.remove_prefix(localShadowPrefix.size());
  constexpr std::string_view planarPrefix = "planar-reflection:";
  const bool planar = requestedContract.starts_with(planarPrefix);
  if (planar) requestedContract.remove_prefix(planarPrefix.size());
  const auto expectedContract = requestedContract;
  std::vector<DescriptorBinding> fullContract;
  if (expectedContract.starts_with("deferred-records-") || expectedContract.starts_with("deferred-resolve-") ||
      expectedContract.starts_with("deferred-ssgi-")) {
    const bool records = expectedContract.starts_with("deferred-records-");
    const auto count = expectedContract.back() - '0';
    const bool ssgi = expectedContract.starts_with("deferred-ssgi-");
    if (ssgi ? (count != 4 && count != 6 && count != 7)
             : (count < (records ? 2 : 5) || count > (records ? 5 : 9))) return false;
    fullContract.push_back({.set = 0, .binding = 0,
        .type = atlantis::shader_system::DescriptorType::UniformBuffer,
        .stage = records ? ShaderStage::Vertex : ShaderStage::Fragment});
    for (std::uint32_t binding = 1; binding <= static_cast<std::uint32_t>(count); ++binding) {
      fullContract.push_back({.set = 0, .binding = binding,
          .type = atlantis::shader_system::DescriptorType::Sampler, .stage = ShaderStage::Fragment});
    }
  } else if (expectedContract == "minimal-renderer") {
    fullContract = minimalRendererExpectedDescriptorContract();
  } else if (expectedContract == "textured-material") {
    fullContract = texturedMaterialExpectedDescriptorContract();
  } else if (expectedContract == "lit-textured") {
    fullContract = litTexturedExpectedDescriptorContract();
  } else if (expectedContract == "pbr-direct-lit") {
    fullContract = pbrDirectLitExpectedDescriptorContract();
  } else if (expectedContract == "pbr-ibl" || expectedContract == "pbr-ibl-occlusion" ||
             expectedContract == "pbr-ibl-occlusion-packed" || expectedContract == "pbr-ibl-normal-map-occlusion" ||
             expectedContract == "pbr-ibl-normal-map-occlusion-packed") {
    const bool normal = expectedContract.starts_with("pbr-ibl-normal-map");
    fullContract = normal ? pbrIblNormalMapExpectedDescriptorContract() : pbrIblExpectedDescriptorContract();
    auto binding = normal ? 7u : 6u;
    if (expectedContract.ends_with("-packed")) {
      fullContract.push_back({.set = 0, .binding = binding++, .type = atlantis::shader_system::DescriptorType::Sampler,
                              .stage = ShaderStage::Fragment});
    }
    if (expectedContract != "pbr-ibl") {
      fullContract.push_back({.set = 0, .binding = binding, .type = atlantis::shader_system::DescriptorType::Sampler,
                              .stage = ShaderStage::Fragment});
    }
  } else if (expectedContract == "pbr-direct-lit-metallic-roughness" ||
             expectedContract == "pbr-direct-lit-normal-map-metallic-roughness") {
    const bool normal = expectedContract == "pbr-direct-lit-normal-map-metallic-roughness";
    fullContract = normal ? pbrDirectLitNormalMapExpectedDescriptorContract() : pbrDirectLitExpectedDescriptorContract();
    fullContract.push_back({.set = 0, .binding = normal ? 5u : 4u,
                            .type = atlantis::shader_system::DescriptorType::Sampler,
                            .stage = ShaderStage::Fragment});
  } else if (expectedContract == "pbr-direct-lit-normal-map") {
    fullContract = pbrDirectLitNormalMapExpectedDescriptorContract();
  } else if (expectedContract == "pbr-ibl-normal-map") {
    fullContract = pbrIblNormalMapExpectedDescriptorContract();
  } else if (expectedContract == "pbr-clearcoat-ibl") {
    fullContract = pbrClearcoatIblExpectedDescriptorContract();
  } else if (expectedContract == "pbr-clearcoat-ibl-normal-map") {
    fullContract = pbrClearcoatIblNormalMapExpectedDescriptorContract();
  } else if (expectedContract == "pbr-sheen-ibl") {
    fullContract = pbrSheenIblExpectedDescriptorContract();
  } else if (expectedContract == "pbr-sheen-ibl-normal-map") {
    fullContract = pbrSheenIblNormalMapExpectedDescriptorContract();
  } else if (expectedContract == "pbr-anisotropic-ibl") {
    fullContract = pbrAnisotropicIblExpectedDescriptorContract();
  } else if (expectedContract == "pbr-anisotropic-ibl-normal-map") {
    fullContract = pbrAnisotropicIblNormalMapExpectedDescriptorContract();
  } else if (expectedContract == "output-transform-unorm" || expectedContract == "output-transform-srgb" ||
             expectedContract == "shadow-grade-output") {
    // Plan 0024 Milestone 3 (ADR-0068 D-10): both output-transform
    // variants share the identical descriptor contract -- one function,
    // not two.
    fullContract = outputTransformExpectedDescriptorContract();
  } else if (expectedContract == "look_lut" || expectedContract == "shadow_look_lut") {
    fullContract = outputTransformExpectedDescriptorContract();
    fullContract.push_back({.set = 0, .binding = 1,
                            .type = atlantis::shader_system::DescriptorType::Sampler,
                            .stage = ShaderStage::Fragment});
  } else if (expectedContract == "ssgi_trace" || expectedContract == "ssgi_compose") {
    fullContract = outputTransformExpectedDescriptorContract();
    const std::uint32_t count = expectedContract == "ssgi_trace" ? 3 : 4;
    for (std::uint32_t binding = 1; binding < count; ++binding) {
      fullContract.push_back({.set = 0, .binding = binding,
                              .type = atlantis::shader_system::DescriptorType::Sampler,
                              .stage = ShaderStage::Fragment});
    }
  } else if (expectedContract == "taa_resolve" || expectedContract == "taa_composite") {
    fullContract = outputTransformExpectedDescriptorContract();
    if (expectedContract == "taa_resolve") {
      for (std::uint32_t binding = 1; binding <= 2; ++binding) {
        fullContract.push_back({.set = 0, .binding = binding,
                                .type = atlantis::shader_system::DescriptorType::Sampler,
                                .stage = ShaderStage::Fragment});
      }
    }
  } else if (expectedContract == "ambient_occlusion" || expectedContract == "ambient_occlusion_resolve" ||
             expectedContract == "depth_of_field") {
    fullContract = outputTransformExpectedDescriptorContract();
    if (expectedContract != "ambient_occlusion")
      fullContract.push_back({.set = 0, .binding = 1, .type = atlantis::shader_system::DescriptorType::Sampler,
                              .stage = ShaderStage::Fragment});
  } else if (expectedContract == "bloom-downsample") {
    // Plan 0044 Milestone 1 (ADR-0092 Decision 3).
    fullContract = bloomDownsampleExpectedDescriptorContract();
  } else if (expectedContract == "bloom-upsample") {
    fullContract = bloomUpsampleExpectedDescriptorContract();
  } else if (expectedContract == "bloom-composite") {
    fullContract = bloomCompositeExpectedDescriptorContract();
  } else if (expectedContract == "editor-ui") {
    // Plan 0056 P5 (ADR-0108 D3).
    fullContract = editorUiExpectedDescriptorContract();
  } else if (expectedContract == "sky") {
    fullContract = skyExpectedDescriptorContract();
  } else if (expectedContract == "shadow-cast") {
    fullContract = shadowCastExpectedDescriptorContract();
  } else if (expectedContract == "local-shadow-cast") {
    fullContract.clear();
  } else if (expectedContract == "viewport-overlay") {
    // Plan 0066 P3 (ADR-0132 D3).
    fullContract = viewportOverlayExpectedDescriptorContract();
  } else if (expectedContract == "selection-mask") {
    fullContract = selectionMaskExpectedDescriptorContract();
  } else if (expectedContract == "selection-outline") {
    fullContract = selectionOutlineExpectedDescriptorContract();
  } else {
    std::cerr << "atlantis_shader_compiler: unknown --expected-contract value '" << expectedContract << "'\n";
    return false;
  }
  for (const bool extraSampler : {localShadow || planar, screenAo}) {
    if (!extraSampler) continue;
    std::uint32_t nextBinding = 0;
    for (const auto& binding : fullContract) nextBinding = (std::max)(nextBinding, binding.binding + 1);
    fullContract.push_back({.set = 0, .binding = nextBinding,
        .type = atlantis::shader_system::DescriptorType::Sampler, .stage = ShaderStage::Fragment});
  }
  std::vector<DescriptorBinding> scoped;
  std::copy_if(fullContract.begin(), fullContract.end(), std::back_inserter(scoped),
               [stage](const DescriptorBinding& binding) { return binding.stage == stage; });

  const auto result = validateDescriptorContract(metadata, scoped);
  if (result.isErr()) {
    std::cerr << "atlantis_shader_compiler: descriptor contract validation failed for entry point '"
              << metadata.entryPointName << "'\n";
    return false;
  }
  return true;
}

[[nodiscard]] bool validateExplicitDescriptorContract(const ReflectionMetadata& metadata, ShaderStage stage,
                                                      const ExplicitShaderContract& contract) {
  std::vector<DescriptorBinding> fullContract;
  if (contract.uniformStages == UniformStages::Vertex || contract.uniformStages == UniformStages::VertexAndFragment) {
    fullContract.push_back({.set = 0,
                            .binding = 0,
                            .type = atlantis::shader_system::DescriptorType::UniformBuffer,
                            .stage = ShaderStage::Vertex});
  }
  if (contract.uniformStages == UniformStages::Fragment || contract.uniformStages == UniformStages::VertexAndFragment) {
    fullContract.push_back({.set = 0,
                            .binding = 0,
                            .type = atlantis::shader_system::DescriptorType::UniformBuffer,
                            .stage = ShaderStage::Fragment});
  }
  const std::uint32_t firstSampler = contract.uniformStages == UniformStages::None ? 0U : 1U;
  for (std::uint32_t i = 0; i < contract.samplerCount; ++i) {
    fullContract.push_back({.set = 0,
                            .binding = firstSampler + i,
                            .type = atlantis::shader_system::DescriptorType::Sampler,
                            .stage = ShaderStage::Fragment});
  }
  if (contract.hasVertexStorageBuffer) {
    fullContract.push_back({.set = 0,
                            .binding = 9U,
                            .type = atlantis::shader_system::DescriptorType::StorageBuffer,
                            .stage = ShaderStage::Vertex});
  }
  for (std::uint32_t i = 0; i < contract.fragmentStorageBufferCount; ++i) {
    fullContract.push_back({.set = 0,
                            .binding = 10U + i,
                            .type = atlantis::shader_system::DescriptorType::StorageBuffer,
                            .stage = ShaderStage::Fragment});
  }
  std::vector<DescriptorBinding> scoped;
  std::copy_if(fullContract.begin(), fullContract.end(), std::back_inserter(scoped),
               [stage](const DescriptorBinding& binding) { return binding.stage == stage; });
  const auto result = validateDescriptorContract(metadata, scoped);
  if (result.isErr()) {
    std::cerr << "atlantis_shader_compiler: explicit descriptor contract validation failed for entry point '"
              << metadata.entryPointName << "'\n";
    return false;
  }
  return true;
}

[[nodiscard]] bool validateExplicitPushConstants(const ReflectionMetadata& metadata, ShaderStage stage,
                                                 std::uint32_t expectedSizeBytes) {
  std::vector<PushConstantRange> expected;
  if (expectedSizeBytes > 0) {
    expected.push_back(PushConstantRange{.offsetBytes = 0, .sizeBytes = expectedSizeBytes, .stage = stage});
  }
  if (metadata.pushConstantRanges != expected) {
    std::cerr << "atlantis_shader_compiler: explicit push-constant layout mismatch (expected " << expectedSizeBytes
              << " bytes)\n";
    return false;
  }
  return true;
}

// Step 8: push-constant validation. This material's own fixed
// expectation is vertex-only (mirroring the original GLSL pair, where
// only the vertex shader ever declared a push_constant block). A real
// captured sample shows Slang's own raw JSON lists a pushConstantBuffer
// resource in EVERY entry point's bindings[] that can see it in module
// scope, regardless of whether that entry point's own compiled SPIR-V
// actually references it (confirmed by disassembly -- see
// slang_json_transform.cpp's own top comment) -- so this check
// deliberately only runs against the vertex stage's own metadata; a
// stray PushConstantRange on the fragment stage's own metadata is
// expected, harmless, and not validated here.
// Plan 0023 Milestone 3 and Plan 0025 Milestone 5: both PBR variants expect a
// 96-byte block (PbrPushConstants, ADR-0067 D-3) here; the other three
// contracts (minimal-renderer/textured-material/lit-textured) keep the
// existing 64-byte (ObjectToWorldOnly) expectation, unchanged.
// Plan 0024 Milestone 3 (ADR-0068 D-10): the sky contract expects a
// genuinely EMPTY range list -- the fullscreen triangle needs no
// per-draw transform, and Slang's raw JSON has no pushConstantBuffer
// resource to reflect at all when a shader declares none. Plan 0031
// (ADR-0075 Decision 8): both output-transform contracts now expect a
// real, non-empty entry instead -- a real slangc compile (recorded
// during Spec 0031/ADR-0075 drafting) confirmed a 4-byte
// ExposurePushConstants declaration, visible at module scope but read
// only by fragmentMain, still produces this same stray-vertex-side
// entry, matching the identical "present regardless of real per-stage
// usage" shape this file's own top comment already documents for the
// unrelated PBR pair.
[[nodiscard]] bool validatePushConstantsForVertexStage(const ReflectionMetadata& vertexMetadata,
                                                        const std::string& expectedContract) {
  std::vector<PushConstantRange> expected;
  if (expectedContract.starts_with("deferred-records-") || expectedContract.starts_with("deferred-resolve-") ||
      expectedContract.starts_with("deferred-ssgi-")) {
    const auto size = expectedContract.starts_with("deferred-ssgi-") ? 48U :
        expectedContract.starts_with("deferred-records-") ? 112U : 80U;
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = size, .stage = ShaderStage::Vertex}};
  } else if (expectedContract == "sky" || expectedContract == "taa_composite") {
    // expected stays empty -- the sky's own fullscreen triangle needs no
    // per-draw transform either (Plan 0026 Milestone 4).
  } else if (expectedContract == "output-transform-unorm" || expectedContract == "output-transform-srgb") {
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = 32, .stage = ShaderStage::Vertex}};
  } else if (expectedContract == "look_lut" || expectedContract == "shadow_look_lut") {
    const std::uint32_t size = expectedContract == "look_lut" ? 36 : 48;
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = size, .stage = ShaderStage::Vertex}};
  } else if (expectedContract == "shadow-grade-output" || expectedContract == "bloom-downsample" ||
             expectedContract == "bloom-upsample" || expectedContract == "bloom-composite") {
    // Plan 0044 Milestone 1: renderer::Bloom*PushConstants, 16 bytes each.
    // Spec 0220: shadow-grade-output appends 28-byte lens params (16 -> 44).
    const std::uint32_t size = expectedContract == "shadow-grade-output" ? 44U : 16U;
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = size, .stage = ShaderStage::Vertex}};
  } else if (expectedContract == "taa_resolve") {
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = 112, .stage = ShaderStage::Vertex}};
  } else if (expectedContract == "ssgi_trace" || expectedContract == "ssgi_compose") {
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = 48, .stage = ShaderStage::Vertex}};
  } else if (expectedContract == "ambient_occlusion" || expectedContract == "ambient_occlusion_resolve" ||
             expectedContract == "depth_of_field") {
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = 48, .stage = ShaderStage::Vertex}};
  } else if (expectedContract == "editor-ui") {
    // Plan 0056 P5: renderer::UiOverlayPushConstants (ui_overlay.cpp), 16 bytes.
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = 16, .stage = ShaderStage::Vertex}};
  } else if (expectedContract == "viewport-overlay") {
    // Plan 0066 P3: renderer's ViewportOverlayPushConstants (viewport_overlay.cpp), 16 bytes.
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = 16, .stage = ShaderStage::Vertex}};
  } else if (expectedContract == "selection-outline") {
    // Plan 0066 P3: renderer's SelectionOutlinePushConstants (viewport_overlay.cpp), 32 bytes.
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = 32, .stage = ShaderStage::Vertex}};
  } else {
    // Plan 0035 Milestone 2 (ADR-0081): pbr-clearcoat-ibl/pbr-clearcoat-
    // ibl-normal-map share this same 96-byte expectation -- a real
    // coincidence, not a merge of the two contracts: PbrClearcoatPushConstants
    // (src/renderer/src/pbr_clearcoat_push_constants.h) is its own,
    // independent struct that happens to total the identical 96 bytes
    // PbrPushConstants does, confirmed by that struct's own
    // static_asserts, not assumed here.
    // Plan 0035 Milestone 4 (ADR-0081 D-3/D-4): PbrAnisotropicPushConstants
    // shares this 96-byte bucket too -- anisotropyFactor/anisotropyRotation
    // are both plain scalars (unlike sheenColor's own vec3), so they pack
    // tightly right after roughnessFactor (offset 88-96) with no
    // alignment padding needed, confirmed by a real slangc compile of
    // pbr_anisotropic_ibl.slang/pbr_anisotropic_ibl_normal_map.slang and
    // cross-checked against PbrAnisotropicPushConstants's own MSVC
    // static_assert (src/renderer/src/pbr_anisotropic_push_constants.h).
    const bool isPbr = expectedContract == "pbr-direct-lit" || expectedContract == "pbr-ibl" ||
                       expectedContract == "pbr-ibl-occlusion" ||
                       expectedContract == "pbr-ibl-occlusion-packed" ||
                       expectedContract == "pbr-ibl-normal-map-occlusion" ||
                       expectedContract == "pbr-ibl-normal-map-occlusion-packed" ||
                       expectedContract == "pbr-direct-lit-metallic-roughness" ||
                       expectedContract == "pbr-direct-lit-normal-map-metallic-roughness" ||
                       expectedContract == "pbr-direct-lit-normal-map" || expectedContract == "pbr-ibl-normal-map" ||
                       expectedContract == "pbr-clearcoat-ibl" || expectedContract == "pbr-clearcoat-ibl-normal-map" ||
                       expectedContract == "pbr-anisotropic-ibl" || expectedContract == "pbr-anisotropic-ibl-normal-map";
    // Plan 0035 Milestone 3 (ADR-0081 D-3/D-4): PbrSheenPushConstants
    // does NOT share the 96-byte bucket above -- sheenColor's real vec3
    // alignment padding (ADR-0081's own flagged tipping-point risk)
    // pushes this struct to a measured 112 bytes (64 objectToWorld + 16
    // baseColorFactor + 4 metallicFactor + 4 roughnessFactor + 8 bytes
    // alignment padding + 12 sheenColor + 4 sheenRoughness), confirmed
    // by a real slangc compile of pbr_sheen_ibl.slang/
    // pbr_sheen_ibl_normal_map.slang (this value is not assumed) and
    // cross-checked against PbrSheenPushConstants's own MSVC
    // static_assert (src/renderer/src/pbr_sheen_push_constants.h).
    const bool isPbrSheen = expectedContract == "pbr-sheen-ibl" || expectedContract == "pbr-sheen-ibl-normal-map";
    // Plan 0041 Milestone 2 (Spec 0041 R5): 96 -> 112 and 112 -> 128 with
    // emissiveFactor. One of three hand-kept copies of these sizes -- the
    // others are the Renderer's static_asserts (src/renderer/src/
    // pbr*_push_constants.h) and Runtime's pushConstantSizeBytesFor()
    // (material_realization.cpp); this tool may not include a Renderer
    // private header. pbr_reflection_cross_check_tests.cpp ties all three
    // to live slangc reflection.
    const std::uint32_t expectedSizeBytes = isPbr ? 112 : (isPbrSheen ? 128 : sizeof(float) * 16);
    expected = {PushConstantRange{.offsetBytes = 0, .sizeBytes = expectedSizeBytes, .stage = ShaderStage::Vertex}};
  }
  if (vertexMetadata.pushConstantRanges != expected) {
    std::cerr << "atlantis_shader_compiler: vertex stage push-constant layout does not match the fixed "
                 "expectation for contract '"
              << expectedContract << "'\n";
    for (const auto& range : vertexMetadata.pushConstantRanges) {
      std::cerr << "  actual: offset=" << range.offsetBytes << " size=" << range.sizeBytes << "\n";
    }
    for (const auto& range : expected) {
      std::cerr << "  expected: offset=" << range.offsetBytes << " size=" << range.sizeBytes << "\n";
    }
    return false;
  }
  return true;
}

// Plan 0023 Milestone 3 (ADR-0067 D-4): a second, new check, run only
// for both PBR variants and (Plan 0031) both output-transform variants
// -- unlike UnlitTextured/LitTextured (where a fragment-stage
// pushConstantBuffer reflection entry is the already-documented
// "stray, harmless, unread" case, see
// validateDescriptorContractForStage()'s own header comment above),
// PbrDirectLit's and the output-transform pass's own fragment stages
// each genuinely read push-constant data, so their reflected range
// must be validated too.
[[nodiscard]] bool validatePushConstantsForFragmentStage(const ReflectionMetadata& fragmentMetadata,
                                                          std::uint32_t expectedSizeBytes) {
  const std::vector<PushConstantRange> expected = {
      PushConstantRange{.offsetBytes = 0, .sizeBytes = expectedSizeBytes, .stage = ShaderStage::Fragment}};
  if (fragmentMetadata.pushConstantRanges != expected) {
    std::cerr << "atlantis_shader_compiler: fragment stage push-constant layout does not match the fixed "
                 "expectation (offset 0, size "
              << expectedSizeBytes << ", fragment stage)\n";
    return false;
  }
  return true;
}

// Step 9: every vertex-input location must be explicit and unique --
// a narrow, redundant sanity check on the SHAPE transform already
// produced (Slang itself already rejects two [[vk::location]] collisions
// as a compile error, caught at step 3).
[[nodiscard]] bool validateUniqueVertexInputLocations(const ReflectionMetadata& vertexMetadata) {
  std::vector<std::uint32_t> locations;
  for (const auto& attribute : vertexMetadata.vertexInputAttributes) locations.push_back(attribute.location);
  std::sort(locations.begin(), locations.end());
  if (std::adjacent_find(locations.begin(), locations.end()) != locations.end()) {
    std::cerr << "atlantis_shader_compiler: duplicate vertex-input location detected\n";
    return false;
  }
  return true;
}

// Step 12: supplementary cross-stage interface check -- vertex's own
// varying outputs must be a superset of fragment's own varying inputs,
// by location index.
[[nodiscard]] bool validateCrossStageInterface(const ReflectionMetadata& vertexMetadata,
                                                const ReflectionMetadata& fragmentMetadata) {
  for (const auto location : fragmentMetadata.varyingInputLocations) {
    const bool found = std::find(vertexMetadata.varyingOutputLocations.begin(),
                                  vertexMetadata.varyingOutputLocations.end(),
                                  location) != vertexMetadata.varyingOutputLocations.end();
    if (!found) {
      std::cerr << "atlantis_shader_compiler: fragment stage reads varying location " << location
                << " that the vertex stage does not write\n";
      return false;
    }
  }
  return true;
}

// Section 7's publish transaction (14b-14f already has 14a -- stale
// stamp deletion -- performed by the caller before this function is
// even reached). Renames the four temp-directory artifacts to their
// final OUTPUT_DIR paths, then writes the stamp last -- only once all
// four renames have succeeded. On any failure, best-effort removes
// whichever final-path files THIS invocation already renamed before
// failing, and always removes the whole temp directory, regardless of
// outcome.
[[nodiscard]] bool publishArtifacts(const CompileAndValidateRequest& request, const std::filesystem::path& tempDir,
                                     const StageResult& vertexResult, const StageResult& fragmentResult) {
  const std::string name = request.stampPath.filename().stem().string();
  const std::filesystem::path vertSpirvFinal = request.outputDir / (name + ".vert.spv");
  const std::filesystem::path vertReflFinal = request.outputDir / (name + ".vert.refl.json");
  const std::filesystem::path fragSpirvFinal = request.outputDir / (name + ".frag.spv");
  const std::filesystem::path fragReflFinal = request.outputDir / (name + ".frag.refl.json");

  const std::filesystem::path tempVertRefl = tempDir / "vert.refl.json";
  const std::filesystem::path tempFragRefl = tempDir / "frag.refl.json";
  if (saveReflectionMetadata(vertexResult.metadata, tempVertRefl).isErr() ||
      saveReflectionMetadata(fragmentResult.metadata, tempFragRefl).isErr()) {
    std::cerr << "atlantis_shader_compiler: failed to write reflection metadata to the temp publish directory\n";
    std::filesystem::remove_all(tempDir);
    return false;
  }

  const std::vector<std::pair<std::filesystem::path, std::filesystem::path>> renames = {
      {vertexResult.tempSpirvPath, vertSpirvFinal},
      {tempVertRefl, vertReflFinal},
      {fragmentResult.tempSpirvPath, fragSpirvFinal},
      {tempFragRefl, fragReflFinal},
  };

  std::vector<std::filesystem::path> published;
  for (const auto& [from, to] : renames) {
    std::error_code renameError;
    std::filesystem::rename(from, to, renameError);
    if (renameError) {
      std::cerr << "atlantis_shader_compiler: failed to publish artifact " << to.string() << "\n";
      // 14f: best-effort remove whatever THIS invocation already
      // published before this failure -- the stamp is never written,
      // so a subsequent build always retries regardless of whether
      // this cleanup itself fully succeeds.
      for (const auto& alreadyPublished : published) {
        std::error_code removeError;
        std::filesystem::remove(alreadyPublished, removeError);
      }
      std::filesystem::remove_all(tempDir);
      return false;
    }
    published.push_back(to);
  }

  // 14e: the stamp itself, via the same temp-then-rename pattern,
  // written strictly last -- only reached once all four real files are
  // already safely in place. Content is a plain text record, useful for
  // human debugging, never parsed back by any Atlantis code.
  const std::filesystem::path tempStamp = tempDir / "stamp.tmp";
  {
    std::ofstream stampFile(tempStamp, std::ios::binary | std::ios::trunc);
    stampFile << "sdkProvenance: " << vertexResult.metadata.sdkProvenance << "\n";
    if (!stampFile.good()) {
      std::filesystem::remove_all(tempDir);
      return false;
    }
  }
  std::error_code stampRenameError;
  std::filesystem::rename(tempStamp, request.stampPath, stampRenameError);
  std::filesystem::remove_all(tempDir);
  return !stampRenameError;
}

[[nodiscard]] bool publishFragmentOnlyArtifacts(const CompileAndValidateRequest& request,
                                                const std::filesystem::path& tempDir,
                                                const StageResult& fragmentResult) {
  const std::string name = request.stampPath.filename().stem().string();
  const std::filesystem::path fragSpirvFinal = request.outputDir / (name + ".frag.spv");
  const std::filesystem::path fragReflFinal = request.outputDir / (name + ".frag.refl.json");

  const std::filesystem::path tempFragRefl = tempDir / "frag.refl.json";
  if (saveReflectionMetadata(fragmentResult.metadata, tempFragRefl).isErr()) {
    std::cerr << "atlantis_shader_compiler: failed to write fragment reflection metadata to temp dir\n";
    std::filesystem::remove_all(tempDir);
    return false;
  }

  const std::vector<std::pair<std::filesystem::path, std::filesystem::path>> renames = {
      {fragmentResult.tempSpirvPath, fragSpirvFinal},
      {tempFragRefl, fragReflFinal},
  };
  std::vector<std::filesystem::path> published;
  for (const auto& [from, to] : renames) {
    std::error_code renameError;
    std::filesystem::rename(from, to, renameError);
    if (renameError) {
      std::cerr << "atlantis_shader_compiler: failed to publish artifact " << to.string() << "\n";
      for (const auto& alreadyPublished : published) {
        std::error_code removeError;
        std::filesystem::remove(alreadyPublished, removeError);
      }
      std::filesystem::remove_all(tempDir);
      return false;
    }
    published.push_back(to);
  }

  const std::filesystem::path tempStamp = tempDir / "stamp.tmp";
  {
    std::ofstream stampFile(tempStamp, std::ios::binary | std::ios::trunc);
    stampFile << "sdkProvenance: " << fragmentResult.metadata.sdkProvenance << "\n";
    if (!stampFile.good()) {
      std::filesystem::remove_all(tempDir);
      return false;
    }
  }
  std::error_code stampRenameError;
  std::filesystem::rename(tempStamp, request.stampPath, stampRenameError);
  std::filesystem::remove_all(tempDir);
  return !stampRenameError;
}

[[nodiscard]] bool publishVertexOnlyArtifacts(const CompileAndValidateRequest& request,
                                              const std::filesystem::path& tempDir,
                                              const StageResult& vertexResult) {
  const std::string name = request.stampPath.filename().stem().string();
  const std::filesystem::path vertSpirvFinal = request.outputDir / (name + ".vert.spv");
  const std::filesystem::path vertReflFinal = request.outputDir / (name + ".vert.refl.json");

  const std::filesystem::path tempVertRefl = tempDir / "vert.refl.json";
  if (saveReflectionMetadata(vertexResult.metadata, tempVertRefl).isErr()) {
    std::cerr << "atlantis_shader_compiler: failed to write vertex reflection metadata to temp dir\n";
    std::filesystem::remove_all(tempDir);
    return false;
  }

  const std::vector<std::pair<std::filesystem::path, std::filesystem::path>> renames = {
      {vertexResult.tempSpirvPath, vertSpirvFinal},
      {tempVertRefl, vertReflFinal},
  };
  std::vector<std::filesystem::path> published;
  for (const auto& [from, to] : renames) {
    std::error_code renameError;
    std::filesystem::rename(from, to, renameError);
    if (renameError) {
      std::cerr << "atlantis_shader_compiler: failed to publish artifact " << to.string() << "\n";
      for (const auto& alreadyPublished : published) {
        std::error_code removeError;
        std::filesystem::remove(alreadyPublished, removeError);
      }
      std::filesystem::remove_all(tempDir);
      return false;
    }
    published.push_back(to);
  }

  const std::filesystem::path tempStamp = tempDir / "stamp.tmp";
  {
    std::ofstream stampFile(tempStamp, std::ios::binary | std::ios::trunc);
    stampFile << "sdkProvenance: " << vertexResult.metadata.sdkProvenance << "\n";
    if (!stampFile.good()) {
      std::filesystem::remove_all(tempDir);
      return false;
    }
  }
  std::error_code stampRenameError;
  std::filesystem::rename(tempStamp, request.stampPath, stampRenameError);
  std::filesystem::remove_all(tempDir);
  return !stampRenameError;
}

[[nodiscard]] bool publishComputeOnlyArtifacts(const CompileAndValidateRequest& request,
                                               const std::filesystem::path& tempDir,
                                               const StageResult& computeResult) {
  const std::string name = request.stampPath.filename().stem().string();
  const std::filesystem::path compSpirvFinal = request.outputDir / (name + ".comp.spv");
  const std::filesystem::path compReflFinal = request.outputDir / (name + ".comp.refl.json");

  const std::filesystem::path tempCompRefl = tempDir / "comp.refl.json";
  if (saveReflectionMetadata(computeResult.metadata, tempCompRefl).isErr()) {
    std::cerr << "atlantis_shader_compiler: failed to write compute reflection metadata to temp dir\n";
    std::filesystem::remove_all(tempDir);
    return false;
  }

  const std::vector<std::pair<std::filesystem::path, std::filesystem::path>> renames = {
      {computeResult.tempSpirvPath, compSpirvFinal},
      {tempCompRefl, compReflFinal},
  };
  std::vector<std::filesystem::path> published;
  for (const auto& [from, to] : renames) {
    std::error_code renameError;
    std::filesystem::rename(from, to, renameError);
    if (renameError) {
      std::cerr << "atlantis_shader_compiler: failed to publish artifact " << to.string() << "\n";
      for (const auto& alreadyPublished : published) {
        std::error_code removeError;
        std::filesystem::remove(alreadyPublished, removeError);
      }
      std::filesystem::remove_all(tempDir);
      return false;
    }
    published.push_back(to);
  }

  const std::filesystem::path tempStamp = tempDir / "stamp.tmp";
  {
    std::ofstream stampFile(tempStamp, std::ios::binary | std::ios::trunc);
    stampFile << "sdkProvenance: " << computeResult.metadata.sdkProvenance << "\n";
    if (!stampFile.good()) {
      std::filesystem::remove_all(tempDir);
      return false;
    }
  }
  std::error_code stampRenameError;
  std::filesystem::rename(tempStamp, request.stampPath, stampRenameError);
  std::filesystem::remove_all(tempDir);
  return !stampRenameError;
}

}  // namespace

int compileAndValidate(const CompileAndValidateRequest& request) {
  std::error_code removeStampError;
  std::filesystem::remove(request.stampPath, removeStampError);

  const std::string name = request.stampPath.filename().stem().string();
  const std::filesystem::path tempDir = createUniqueTempDir(request.outputDir, name);

  const auto sdkProvenance = atlantis::shader_system::describeSdkProvenance(request.slangcPath);
  const std::string sdkProvenanceText = sdkProvenance.value_or(std::string("unknown"));

  if (!request.computeEntry.empty()) {
    if (!request.computeContract.has_value()) {
      std::cerr << "atlantis_shader_compiler: compute mode requires explicit compute contract\n";
      std::filesystem::remove_all(tempDir);
      return 1;
    }
    auto computeResult = compileStage(request, tempDir, request.computeEntry, ShaderStage::Compute, sdkProvenanceText);
    if (!computeResult.has_value()) {
      std::filesystem::remove_all(tempDir);
      return 1;
    }
    const auto& contract = *request.computeContract;
    const auto descResult = validateDescriptorContract(computeResult->metadata, contract.bindings);
    if (descResult.isErr()) {
      std::cerr << "atlantis_shader_compiler: compute descriptor contract validation failed for entry point '"
                << computeResult->metadata.entryPointName << "'\n";
      std::filesystem::remove_all(tempDir);
      return 1;
    }
    if (!validateExplicitPushConstants(computeResult->metadata, ShaderStage::Compute, contract.pushConstantBytes)) {
      std::filesystem::remove_all(tempDir);
      return 1;
    }
    return publishComputeOnlyArtifacts(request, tempDir, *computeResult) ? 0 : 1;
  }

  const bool fragmentOnly = !request.vertexReflectionPath.empty();
  const bool vertexOnly = !request.fragmentReflectionPath.empty();
  if (fragmentOnly && vertexOnly) {
    std::cerr << "atlantis_shader_compiler: --vertex-reflection and --fragment-reflection cannot both be set\n";
    std::filesystem::remove_all(tempDir);
    return 1;
  }
  std::optional<StageResult> vertexResult;
  std::optional<ReflectionMetadata> loadedVertexMetadata;
  if (fragmentOnly) {
    auto loaded = loadReflectionMetadata(request.vertexReflectionPath);
    if (loaded.isErr()) {
      std::cerr << "atlantis_shader_compiler: failed to load base vertex reflection '"
                << request.vertexReflectionPath.string() << "'\n";
      std::filesystem::remove_all(tempDir);
      return 1;
    }
    loadedVertexMetadata = std::move(loaded.value());
  } else {
    vertexResult = compileStage(request, tempDir, request.vertexEntry, ShaderStage::Vertex, sdkProvenanceText);
  }
  std::optional<StageResult> fragmentResult;
  std::optional<ReflectionMetadata> loadedFragmentMetadata;
  if (vertexOnly) {
    auto loaded = loadReflectionMetadata(request.fragmentReflectionPath);
    if (loaded.isErr()) {
      std::cerr << "atlantis_shader_compiler: failed to load base fragment reflection '"
                << request.fragmentReflectionPath.string() << "'\n";
      std::filesystem::remove_all(tempDir);
      return 1;
    }
    loadedFragmentMetadata = std::move(loaded.value());
  } else {
    fragmentResult = compileStage(request, tempDir, request.fragmentEntry, ShaderStage::Fragment, sdkProvenanceText);
  }
  if ((!fragmentOnly && !vertexResult.has_value()) || (!vertexOnly && !fragmentResult.has_value())) {
    std::filesystem::remove_all(tempDir);
    return 1;
  }

  const ReflectionMetadata& vertexMeta = fragmentOnly ? *loadedVertexMetadata : vertexResult->metadata;
  const ReflectionMetadata& fragmentMeta = vertexOnly ? *loadedFragmentMetadata : fragmentResult->metadata;
  bool validationOk = true;

  if (request.explicitContract.has_value()) {
    const ExplicitShaderContract& contract = *request.explicitContract;
    if (!fragmentOnly) {
      validationOk = validateExplicitDescriptorContract(vertexMeta, ShaderStage::Vertex, contract) &&
                     validateExplicitPushConstants(vertexMeta, ShaderStage::Vertex, contract.vertexPushConstantBytes) &&
                     validateUniqueVertexInputLocations(vertexMeta);
    }
    if (validationOk) {
      validationOk =
          (vertexOnly || validateExplicitDescriptorContract(fragmentMeta, ShaderStage::Fragment, contract)) &&
          validateCrossStageInterface(vertexMeta, fragmentMeta);
    }
    if (validationOk && !vertexOnly && contract.validateFragmentPushConstants) {
      validationOk = validateExplicitPushConstants(fragmentMeta, ShaderStage::Fragment,
                                                   contract.fragmentPushConstantBytes);
    }
  } else {
    std::string_view originalContract = request.expectedContract;
    if (originalContract.starts_with("ssgi:")) originalContract.remove_prefix(5);
    constexpr std::string_view passthrough = "deferred-passthrough:";
    if (originalContract.starts_with(passthrough)) originalContract.remove_prefix(passthrough.size());
    constexpr std::string_view screenAoPrefix = "screen-ao:";
    if (originalContract.starts_with(screenAoPrefix)) originalContract.remove_prefix(screenAoPrefix.size());
    constexpr std::string_view localShadowPrefix = "local-shadow:";
    if (originalContract.starts_with(localShadowPrefix)) originalContract.remove_prefix(localShadowPrefix.size());
    constexpr std::string_view planarPrefix = "planar-reflection:";
    if (originalContract.starts_with(planarPrefix)) originalContract.remove_prefix(planarPrefix.size());
    const std::string layoutContract(originalContract);
    if (!fragmentOnly) {
      validationOk =
          validateDescriptorContractForStage(vertexMeta, ShaderStage::Vertex, request.expectedContract) &&
          validatePushConstantsForVertexStage(vertexMeta, layoutContract) &&
          validateUniqueVertexInputLocations(vertexMeta);
    }
    if (validationOk) {
      validationOk =
          (vertexOnly ||
           validateDescriptorContractForStage(fragmentMeta, ShaderStage::Fragment, request.expectedContract)) &&
          validateCrossStageInterface(vertexMeta, fragmentMeta);
    }
    if (validationOk && !vertexOnly &&
        (layoutContract.starts_with("deferred-records-") || layoutContract.starts_with("deferred-resolve-") ||
         layoutContract.starts_with("deferred-ssgi-"))) {
      const auto size = layoutContract.starts_with("deferred-ssgi-")
                            ? 48U
                            : (layoutContract.starts_with("deferred-records-") ? 112U : 80U);
      validationOk = validatePushConstantsForFragmentStage(fragmentMeta, size);
    } else if (validationOk && !vertexOnly &&
               (layoutContract == "pbr-direct-lit" || layoutContract == "pbr-ibl" ||
                layoutContract == "pbr-ibl-occlusion" || layoutContract == "pbr-ibl-occlusion-packed" ||
                layoutContract == "pbr-ibl-normal-map-occlusion" ||
                layoutContract == "pbr-ibl-normal-map-occlusion-packed" ||
                layoutContract == "pbr-direct-lit-metallic-roughness" ||
                layoutContract == "pbr-direct-lit-normal-map-metallic-roughness" ||
                layoutContract == "pbr-direct-lit-normal-map" || layoutContract == "pbr-ibl-normal-map" ||
                layoutContract == "pbr-clearcoat-ibl" || layoutContract == "pbr-clearcoat-ibl-normal-map" ||
                layoutContract == "pbr-anisotropic-ibl" || layoutContract == "pbr-anisotropic-ibl-normal-map")) {
      validationOk = validatePushConstantsForFragmentStage(fragmentMeta, 112);
    } else if (validationOk && !vertexOnly &&
               (layoutContract == "pbr-sheen-ibl" || layoutContract == "pbr-sheen-ibl-normal-map")) {
      validationOk = validatePushConstantsForFragmentStage(fragmentMeta, 128);
    } else if (validationOk && !vertexOnly &&
               (layoutContract == "output-transform-unorm" || layoutContract == "output-transform-srgb")) {
      validationOk = validatePushConstantsForFragmentStage(fragmentMeta, 32);
    } else if (validationOk && !vertexOnly && layoutContract == "taa_resolve") {
      validationOk = validatePushConstantsForFragmentStage(fragmentMeta, 112);
    } else if (validationOk && !vertexOnly && (layoutContract == "ssgi_trace" || layoutContract == "ssgi_compose")) {
      validationOk = validatePushConstantsForFragmentStage(fragmentMeta, 48);
    } else if (validationOk && !vertexOnly &&
               (layoutContract == "ambient_occlusion" || layoutContract == "ambient_occlusion_resolve" ||
                layoutContract == "depth_of_field")) {
      validationOk = validatePushConstantsForFragmentStage(fragmentMeta, 48);
    } else if (validationOk && !vertexOnly && (layoutContract == "look_lut" || layoutContract == "shadow_look_lut")) {
      validationOk =
          validatePushConstantsForFragmentStage(fragmentMeta, layoutContract == "look_lut" ? 36 : 48);
    } else if (validationOk && !vertexOnly && layoutContract == "shadow-grade-output") {
      validationOk = validatePushConstantsForFragmentStage(fragmentMeta, 44);
    } else if (validationOk && !vertexOnly && layoutContract == "editor-ui") {
      validationOk = validatePushConstantsForFragmentStage(fragmentMeta, 16);
    } else if (validationOk && !vertexOnly && layoutContract == "selection-outline") {
      validationOk = validatePushConstantsForFragmentStage(fragmentMeta, 32);
    }
  }
  if (!validationOk) {
    std::filesystem::remove_all(tempDir);
    return 1;
  }

  const bool published = fragmentOnly ? publishFragmentOnlyArtifacts(request, tempDir, *fragmentResult)
                                      : (vertexOnly ? publishVertexOnlyArtifacts(request, tempDir, *vertexResult)
                                                    : publishArtifacts(request, tempDir, *vertexResult, *fragmentResult));
  return published ? 0 : 1;
}

}  // namespace atlantis::tools::shader_compiler
