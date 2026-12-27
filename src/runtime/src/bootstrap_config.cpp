#include <atlantis/runtime/bootstrap_config.h>
#include "shader_manifest_bootstrap.h"

#include <atlantis/log.h>
#include <atlantis/shader_system/shader_manifest.h>

#include <cstddef>
#include <filesystem>
#include <string>

namespace atlantis::runtime {

namespace {

[[nodiscard]] std::size_t bloomShaderPathsSet(const BootstrapConfig& config) {
  const std::string* const paths[] = {
      &config.bloomDownsampleVertexShaderSpirvPath,
      &config.bloomDownsampleVertexShaderReflectionPath,
      &config.bloomDownsampleFragmentShaderSpirvPath,
      &config.bloomDownsampleFragmentShaderReflectionPath,
      &config.bloomUpsampleVertexShaderSpirvPath,
      &config.bloomUpsampleVertexShaderReflectionPath,
      &config.bloomUpsampleFragmentShaderSpirvPath,
      &config.bloomUpsampleFragmentShaderReflectionPath,
      &config.bloomCompositeVertexShaderSpirvPath,
      &config.bloomCompositeVertexShaderReflectionPath,
      &config.bloomCompositeFragmentShaderSpirvPath,
      &config.bloomCompositeFragmentShaderReflectionPath};
  std::size_t set = 0;
  for (const std::string* path : paths) set += path->empty() ? 0 : 1;
  return set;
}

constexpr std::size_t kBloomShaderPathCount = 12;

}  // namespace

bool hasBloomShaderPaths(const BootstrapConfig& config) {
  return !config.shaderManifestPath.empty() || bloomShaderPathsSet(config) == kBloomShaderPathCount;
}

atlantis::Result<std::monostate, RuntimeInitError> validateBloomBootstrapConfig(const BootstrapConfig& config) {
  using ResultT = atlantis::Result<std::monostate, RuntimeInitError>;
  const std::size_t set = bloomShaderPathsSet(config);
  if (set != 0 && set != kBloomShaderPathCount) return ResultT::Err(RuntimeInitError::BloomConfigInvalid);
  return ResultT::Ok(std::monostate{});
}

atlantis::Result<std::monostate, RuntimeInitError> validateEnvironmentBootstrapConfig(
    const BootstrapConfig& config) {
  using ResultT = atlantis::Result<std::monostate, RuntimeInitError>;
  const bool hasEnvironment = !config.environmentArtifactPath.empty();
  if (hasEnvironment != !config.environmentMetadataPath.empty()) {
    return ResultT::Err(RuntimeInitError::EnvironmentConfigInvalid);
  }
  if (!config.shaderManifestPath.empty()) {
    return ResultT::Ok(std::monostate{});
  }
  if (hasEnvironment &&
      (config.pbrIblVertexShaderSpirvPath.empty() || config.pbrIblVertexShaderReflectionPath.empty() ||
       config.pbrIblFragmentShaderSpirvPath.empty() || config.pbrIblFragmentShaderReflectionPath.empty())) {
    return ResultT::Err(RuntimeInitError::EnvironmentConfigInvalid);
  }
  // Plan 0026 Milestone 3 (ADR-0071): the sky shader pair is required in
  // exactly the same case, mirroring the pbrIbl check above.
  if (hasEnvironment &&
      (config.skyVertexShaderSpirvPath.empty() || config.skyVertexShaderReflectionPath.empty() ||
       config.skyFragmentShaderSpirvPath.empty() || config.skyFragmentShaderReflectionPath.empty())) {
    return ResultT::Err(RuntimeInitError::EnvironmentConfigInvalid);
  }
  // Plan 0029 Section P15 (BootstrapConfig shader-pair path count
  // correction): pbrIblNormalMap is required in exactly the same case,
  // mirroring the pbrIbl check above -- pbrDirectLitNormalMap is
  // unconditionally required like pbrDirectLit, which this function
  // never validates either (its own emptiness surfaces as
  // ShaderLoadFailed at load time, not here).
  if (hasEnvironment && (config.pbrIblNormalMapVertexShaderSpirvPath.empty() ||
                         config.pbrIblNormalMapVertexShaderReflectionPath.empty() ||
                         config.pbrIblNormalMapFragmentShaderSpirvPath.empty() ||
                         config.pbrIblNormalMapFragmentShaderReflectionPath.empty())) {
    return ResultT::Err(RuntimeInitError::EnvironmentConfigInvalid);
  }
  return ResultT::Ok(std::monostate{});
}

atlantis::Result<std::monostate, RuntimeInitError> validateShadowBootstrapConfig(const BootstrapConfig& config) {
  using ResultT = atlantis::Result<std::monostate, RuntimeInitError>;
  if (!config.shaderManifestPath.empty()) {
    return ResultT::Ok(std::monostate{});
  }
  if (config.shadowCastVertexShaderSpirvPath.empty() || config.shadowCastVertexShaderReflectionPath.empty() ||
      config.shadowCastFragmentShaderSpirvPath.empty() || config.shadowCastFragmentShaderReflectionPath.empty()) {
    return ResultT::Err(RuntimeInitError::ShaderLoadFailed);
  }
  return ResultT::Ok(std::monostate{});
}

namespace detail {

bool resolveBootstrapPathsFromManifest(BootstrapConfig& config) {
  if (config.shaderManifestPath.empty()) return true;
  const auto manifestResult = shader_system::loadShaderManifest(config.shaderManifestPath);
  if (manifestResult.isErr()) {
    ATLANTIS_LOG_ERROR("loadShaderManifest() failed for {}", config.shaderManifestPath);
    return false;
  }
  const auto& manifest = manifestResult.value();
  const auto fillPair = [&](std::string_view id, std::string& vSpv, std::string& vRefl, std::string& fSpv,
                            std::string& fRefl) {
    if (vSpv.empty()) {
      if (const auto p = manifest.resolveVertexSpirv(id)) vSpv = p->generic_string();
    }
    if (vRefl.empty()) {
      if (const auto p = manifest.resolveVertexReflection(id)) vRefl = p->generic_string();
    }
    if (fSpv.empty()) {
      if (const auto p = manifest.resolveFragmentSpirv(id)) fSpv = p->generic_string();
    }
    if (fRefl.empty()) {
      if (const auto p = manifest.resolveFragmentReflection(id)) fRefl = p->generic_string();
    }
  };
  const auto fillFrag = [&](std::string_view id, std::string& fSpv) {
    if (fSpv.empty()) {
      if (const auto p = manifest.resolveFragmentSpirv(id)) fSpv = p->generic_string();
    }
  };

  fillPair("minimal_mesh", config.vertexShaderSpirvPath, config.vertexShaderReflectionPath,
           config.fragmentShaderSpirvPath, config.fragmentShaderReflectionPath);
  fillPair("textured_quad", config.unlitTexturedVertexShaderSpirvPath, config.unlitTexturedVertexShaderReflectionPath,
           config.unlitTexturedFragmentShaderSpirvPath, config.unlitTexturedFragmentShaderReflectionPath);
  fillPair("lit_textured", config.litTexturedVertexShaderSpirvPath, config.litTexturedVertexShaderReflectionPath,
           config.litTexturedFragmentShaderSpirvPath, config.litTexturedFragmentShaderReflectionPath);
  fillPair("pbr_direct_lit", config.pbrDirectLitVertexShaderSpirvPath, config.pbrDirectLitVertexShaderReflectionPath,
           config.pbrDirectLitFragmentShaderSpirvPath, config.pbrDirectLitFragmentShaderReflectionPath);
  fillPair("pbr_direct_lit_normal_map", config.pbrDirectLitNormalMapVertexShaderSpirvPath,
           config.pbrDirectLitNormalMapVertexShaderReflectionPath, config.pbrDirectLitNormalMapFragmentShaderSpirvPath,
           config.pbrDirectLitNormalMapFragmentShaderReflectionPath);
  fillFrag("pbr_direct_lit_metallic_roughness", config.pbrDirectLitMetallicRoughnessFragmentShaderSpirvPath);
  fillFrag("pbr_direct_lit_normal_map_metallic_roughness",
           config.pbrDirectLitNormalMapMetallicRoughnessFragmentShaderSpirvPath);
  fillPair("pbr_ibl", config.pbrIblVertexShaderSpirvPath, config.pbrIblVertexShaderReflectionPath,
           config.pbrIblFragmentShaderSpirvPath, config.pbrIblFragmentShaderReflectionPath);
  fillFrag("pbr_ibl_occlusion", config.pbrIblOcclusionFragmentShaderSpirvPath);
  fillFrag("pbr_ibl_occlusion_packed", config.pbrIblOcclusionPackedFragmentShaderSpirvPath);
  fillPair("pbr_ibl_normal_map", config.pbrIblNormalMapVertexShaderSpirvPath,
           config.pbrIblNormalMapVertexShaderReflectionPath, config.pbrIblNormalMapFragmentShaderSpirvPath,
           config.pbrIblNormalMapFragmentShaderReflectionPath);
  fillFrag("pbr_ibl_normal_map_occlusion", config.pbrIblOcclusionNormalFragmentShaderSpirvPath);
  fillFrag("pbr_ibl_normal_map_occlusion_packed", config.pbrIblOcclusionNormalPackedFragmentShaderSpirvPath);
  fillPair("pbr_clearcoat_ibl", config.pbrClearcoatIblVertexShaderSpirvPath,
           config.pbrClearcoatIblVertexShaderReflectionPath, config.pbrClearcoatIblFragmentShaderSpirvPath,
           config.pbrClearcoatIblFragmentShaderReflectionPath);
  fillPair("pbr_clearcoat_ibl_normal_map", config.pbrClearcoatIblNormalMapVertexShaderSpirvPath,
           config.pbrClearcoatIblNormalMapVertexShaderReflectionPath,
           config.pbrClearcoatIblNormalMapFragmentShaderSpirvPath,
           config.pbrClearcoatIblNormalMapFragmentShaderReflectionPath);
  fillPair("pbr_sheen_ibl", config.pbrSheenIblVertexShaderSpirvPath, config.pbrSheenIblVertexShaderReflectionPath,
           config.pbrSheenIblFragmentShaderSpirvPath, config.pbrSheenIblFragmentShaderReflectionPath);
  fillPair("pbr_sheen_ibl_normal_map", config.pbrSheenIblNormalMapVertexShaderSpirvPath,
           config.pbrSheenIblNormalMapVertexShaderReflectionPath, config.pbrSheenIblNormalMapFragmentShaderSpirvPath,
           config.pbrSheenIblNormalMapFragmentShaderReflectionPath);
  fillPair("pbr_anisotropic_ibl", config.pbrAnisotropicIblVertexShaderSpirvPath,
           config.pbrAnisotropicIblVertexShaderReflectionPath, config.pbrAnisotropicIblFragmentShaderSpirvPath,
           config.pbrAnisotropicIblFragmentShaderReflectionPath);
  fillPair("pbr_anisotropic_ibl_normal_map", config.pbrAnisotropicIblNormalMapVertexShaderSpirvPath,
           config.pbrAnisotropicIblNormalMapVertexShaderReflectionPath,
           config.pbrAnisotropicIblNormalMapFragmentShaderSpirvPath,
           config.pbrAnisotropicIblNormalMapFragmentShaderReflectionPath);
  fillPair("sky", config.skyVertexShaderSpirvPath, config.skyVertexShaderReflectionPath,
           config.skyFragmentShaderSpirvPath, config.skyFragmentShaderReflectionPath);
  fillPair("shadow_cast", config.shadowCastVertexShaderSpirvPath, config.shadowCastVertexShaderReflectionPath,
           config.shadowCastFragmentShaderSpirvPath, config.shadowCastFragmentShaderReflectionPath);
  fillPair("output_transform_unorm", config.outputTransformUnormVertexShaderSpirvPath,
           config.outputTransformUnormVertexShaderReflectionPath, config.outputTransformUnormFragmentShaderSpirvPath,
           config.outputTransformUnormFragmentShaderReflectionPath);
  fillPair("output_transform_srgb", config.outputTransformSrgbVertexShaderSpirvPath,
           config.outputTransformSrgbVertexShaderReflectionPath, config.outputTransformSrgbFragmentShaderSpirvPath,
           config.outputTransformSrgbFragmentShaderReflectionPath);
  fillFrag("output_transform_shadow_grade", config.shadowGradeUnormFragmentSpirvPath);
  fillFrag("output_transform_shadow_grade", config.shadowGradeSrgbFragmentSpirvPath);
  fillPair("bloom_downsample", config.bloomDownsampleVertexShaderSpirvPath,
           config.bloomDownsampleVertexShaderReflectionPath, config.bloomDownsampleFragmentShaderSpirvPath,
           config.bloomDownsampleFragmentShaderReflectionPath);
  fillPair("bloom_upsample", config.bloomUpsampleVertexShaderSpirvPath, config.bloomUpsampleVertexShaderReflectionPath,
           config.bloomUpsampleFragmentShaderSpirvPath, config.bloomUpsampleFragmentShaderReflectionPath);
  fillPair("bloom_composite", config.bloomCompositeVertexShaderSpirvPath,
           config.bloomCompositeVertexShaderReflectionPath, config.bloomCompositeFragmentShaderSpirvPath,
           config.bloomCompositeFragmentShaderReflectionPath);
  return true;
}

void populateShaderArtifactTable(const BootstrapConfig& config, renderer::RenderPipelineShaderSet& shaderSet,
                                 bool includeDeferred) {
  std::filesystem::path manifestPath;
  bool deferredAllowed = includeDeferred;
  if (!config.shaderManifestPath.empty()) {
    manifestPath = config.shaderManifestPath;
  } else if (!config.shadowCastVertexShaderSpirvPath.empty()) {
    const auto sibling =
        std::filesystem::path(config.shadowCastVertexShaderSpirvPath).parent_path().parent_path() /
        "shader_manifest.json";
    if (std::filesystem::exists(sibling)) {
      manifestPath = sibling;
      deferredAllowed = includeDeferred && !config.deferredShaderDirectory.empty();
    }
  }
  if (manifestPath.empty()) return;
  const auto manifestResult = shader_system::loadShaderManifest(manifestPath);
  if (manifestResult.isErr()) return;
  const auto& manifest = manifestResult.value();
  shaderSet.artifacts.reserve(manifest.entries.size());
  for (const auto& entry : manifest.entries) {
    // Spec 0345 / ADR 0379 D3: deferred/probe_gi/* are Forward PBR fragment variants usable without Deferred G-buffers.
    const bool isForwardProbeGi = entry.id.rfind("deferred/probe_gi/", 0) == 0;
    if (!deferredAllowed && !isForwardProbeGi && entry.id.rfind("deferred/", 0) == 0) continue;
    const auto vSpv = manifest.resolveVertexSpirv(entry.id);
    const auto fSpv = manifest.resolveFragmentSpirv(entry.id);
    if (vSpv && fSpv && std::filesystem::exists(*vSpv) && std::filesystem::exists(*fSpv)) {
      shaderSet.artifacts.emplace(entry.id, renderer::ShaderArtifactPaths{*vSpv, *fSpv});
    }
  }
  shaderSet.computeArtifacts.reserve(manifest.computeEntries.size());
  for (const auto& entry : manifest.computeEntries) {
    if (const auto cSpv = manifest.resolveComputeSpirv(entry.id); cSpv && std::filesystem::exists(*cSpv)) {
      shaderSet.computeArtifacts.emplace(entry.id, *cSpv);
    }
  }
}

}  // namespace detail

}  // namespace atlantis::runtime
