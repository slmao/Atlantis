#pragma once

#include <atlantis/renderer/mesh.h>
#include <atlantis/rhi/buffer.h>

#include <array>
#include <cstdint>
#include <optional>

namespace atlantis::renderer {

// Spec 0283 / ADR 0320: Renderer-native automatic screen-coverage MeshLodGroup.
inline constexpr std::uint32_t kMaxMeshLodLevels = 4U;
inline constexpr std::uint8_t kInvalidLodHysteresisSlot = 0xFFU;

struct MeshLodLevel {
  const Mesh* mesh = nullptr;
  // Optional per-vertex 24 B/vert GPU skin weights buffer matching mesh's vertex count (binding 2).
  // Kept null for static meshes; required for skinned LOD swaps so vertex/skin buffers stay 1:1.
  const rhi::Buffer* skinBuffer = nullptr;
  // Minimum projected vertical screen-height fraction [0..1+] to select this LOD level.
  // Levels are ordered finest (index 0) to coarsest (index levelCount - 1) with descending thresholds.
  float minScreenHeight = 0.0f;
};

struct MeshLodGroup {
  std::array<MeshLodLevel, kMaxMeshLodLevels> levels{};
  std::uint32_t levelCount = 0;
  // Fractional screen-height hysteresis deadband around transition thresholds to prevent flicker.
  float hysteresis = 0.02f;
  // Additional LOD steps added during directional shadow-caster rendering (clamped to levelCount - 1).
  std::uint32_t shadowLodBias = 0;
  // Optional minimum effective screen-height fraction below which the draw item is culled (0 = disabled).
  float cullScreenHeight = 0.0f;
  // Optional local-space bounding sphere radius override (> 0) for atomic multi-submesh LOD switching.
  float boundingRadiusOverride = 0.0f;
};

// Frame-scoped camera projection metric & global LOD overrides passed on FrameRenderParams.
struct LodCameraParams {
  std::array<float, 3> cameraWorldPosition{};
  // Absolute vertical projection scale |projection[5]| (= 1 / tan(fovY / 2) for perspective cameras).
  float projectionYScale = 1.0f;
  // Global LOD bias in octaves: positive biases coarser (2^-lodBias), negative biases finer.
  float lodBias = 0.0f;
  // Forced LOD index in [0..kMaxMeshLodLevels-1], or < 0 for automatic screen-coverage selection.
  std::int32_t forcedLod = -1;
};

struct LodSelectionResult {
  const Mesh* mesh = nullptr;
  const rhi::Buffer* skinBuffer = nullptr;
  std::uint8_t lodIndex = 0;
  bool culled = false;
};

// Computes FOV-aware, resolution-independent projected vertical screen-height fraction:
//   screenHeight = (worldRadius * |projectionYScale|) / distance(worldCenter, cameraWorldPosition).
// Returns >= 1.0f when the camera sits inside the bounding sphere so LOD0 is always selected.
[[nodiscard]] float computeProjectedScreenHeight(const std::optional<MeshLocalBounds>& localBounds,
                                                 const std::array<float, 16>& objectToWorld,
                                                 const std::array<float, 3>& cameraWorldPosition,
                                                 float projectionYScale,
                                                 float boundingRadiusOverride = 0.0f) noexcept;

// Selects the effective LOD mesh (and optional skin buffer) for one draw item.
// Updates *hysteresisSlot on primary (non-shadow) queries when non-null; shadow queries never mutate it.
[[nodiscard]] LodSelectionResult selectMeshLod(const MeshLodGroup& group,
                                               const std::optional<MeshLocalBounds>& localBounds,
                                               const std::array<float, 16>& objectToWorld,
                                               const LodCameraParams& camera,
                                               std::uint8_t* hysteresisSlot = nullptr,
                                               bool isShadow = false) noexcept;

}  // namespace atlantis::renderer
