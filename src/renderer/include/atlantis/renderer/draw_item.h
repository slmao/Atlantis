#pragma once

#include <array>

#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>

namespace atlantis::renderer {

// A plain, caller-owned aggregate -- not a scene graph, not registered
// anywhere persistent. mesh/material are borrowed (must outlive the
// Renderer::drawFrame() call they are passed to). objectToWorld is a
// column-major 4x4 float matrix -- Atlantis Core has no public math type
// yet (not part of this spec's scope to add one), so this is a raw,
// fixed-layout array, matching exactly what pushConstant() copies
// verbatim.
struct DrawItem {
  const Mesh* mesh = nullptr;
  const Material* material = nullptr;
  std::array<float, 16> objectToWorld{};
  bool planarReceiver = false;
  rhi::Pipeline* planarProducerPipeline = nullptr;
  rhi::Pipeline* localShadowPipeline = nullptr;
  std::uint32_t localShadowBinding = 0;
  bool omitEnvironmentSpecular = false;
  // Spec 0249 / ADR 0290 D1: optional per-mesh GPU skin weights buffer (binding 2, 24 B/vert)
  // and starting SkinMatrix3x4 index inside FrameRenderParams::skinning->jointPaletteBuffer.
  const rhi::Buffer* skinBuffer = nullptr;
  std::uint32_t skinJointPaletteOffset = 0;
};

}  // namespace atlantis::renderer
