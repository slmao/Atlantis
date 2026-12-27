#pragma once

#include <array>

#include <atlantis/renderer/material.h>
#include <atlantis/renderer/mesh.h>
#include <atlantis/renderer/mesh_lod.h>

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
  // Spec 0251 / ADR 0291 D1: optional per-mesh GPU skin weights buffer (binding 2, 24 B/vert)
  // and starting SkinMatrix3x4 index inside FrameRenderParams::skinning->jointPaletteBuffer.
  const rhi::Buffer* skinBuffer = nullptr;
  std::uint32_t skinJointPaletteOffset = 0;
  // Spec 0332 / ADR 0366: previous-frame SkinMatrix3x4 offset inside jointPaletteBuffer for skinned motion vectors.
  std::uint32_t prevSkinJointPaletteOffset = 0;
  // Spec 0283 / ADR 0320 D1: optional Renderer-native screen-coverage MeshLodGroup and per-entity
  // 1-byte hysteresis slot (caller-owned; null keeps the static single-mesh fast path).
  const MeshLodGroup* lodGroup = nullptr;
  std::uint8_t* lodHysteresisSlot = nullptr;
  // Spec 0289 / ADR 0326 D3: per-mesh vegetation wind sway profile (windAmplitude <= 0 disables sway).
  float windAmplitude = 0.0f;
  float windHeightAnchor = 0.0f;
  float windFrequency = 1.0f;
  // Spec 0326 / ADR 0360: stable non-zero rigid-body identity for ProbeSurfel dynamic attachment (0 = static/skinned).
  std::uint64_t dynamicBodyId = 0;
  // Spec 0340 / ADR 0374: optional per-entity linear emissive RGB override without mutating immutable Material.
  std::array<float, 3> emissiveOverride{0.0f, 0.0f, 0.0f};
  bool hasEmissiveOverride = false;
};

}  // namespace atlantis::renderer
