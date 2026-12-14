#pragma once

#include <atlantis/renderer/scene_render_pipeline.h>
#include <atlantis/runtime/bootstrap_config.h>

#include <string_view>

namespace atlantis::runtime::detail {

// Populates any empty legacy shader path fields on `config` from `config.shaderManifestPath`.
// Returns false if `config.shaderManifestPath` is non-empty and fails to load.
[[nodiscard]] bool resolveBootstrapPathsFromManifest(BootstrapConfig& config);

// Populates `shaderSet.artifacts` from `config.shaderManifestPath` (or a sibling shader_manifest.json
// when legacy per-path BootstrapConfig fields are used). Called after scene bake so JSON AST
// allocations do not perturb initial scene heap locality.
void populateShaderArtifactTable(const BootstrapConfig& config, renderer::RenderPipelineShaderSet& shaderSet,
                                 bool includeDeferred);

}  // namespace atlantis::runtime::detail
