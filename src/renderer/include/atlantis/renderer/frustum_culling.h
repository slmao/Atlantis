#pragma once

#include <array>

#include <atlantis/renderer/draw_item.h>
#include <atlantis/renderer/mesh.h>

namespace atlantis::renderer {

// Spec 0198 / ADR 0239 D1: conservative Vulkan [0, 1] homogeneous clip-space OBB test.
// Evaluates whether the local-space axis-aligned box `bounds`, transformed by `objectToClip`
// (column-major `clip * world`), can intersect the Vulkan clip volume:
//   -w <= x <= w, -w <= y <= w, 0 <= z <= w.
// Conservatively returns true if any matrix/bound entry is non-finite or if bounds are inverted.
[[nodiscard]] bool overlapsClipBox(const std::array<float, 16>& objectToClip,
                                   const MeshLocalBounds& bounds) noexcept;

// Multiplies column-major `clip * world` and tests `bounds` via overlapsClipBox().
[[nodiscard]] bool overlapsViewFrustum(const std::array<float, 16>& clip, const std::array<float, 16>& world,
                                       const MeshLocalBounds& bounds) noexcept;

// Convenience overload accepting raw minimum/maximum corners.
[[nodiscard]] bool overlapsViewFrustum(const std::array<float, 16>& clip, const std::array<float, 16>& world,
                                       const std::array<float, 3>& minimum,
                                       const std::array<float, 3>& maximum) noexcept;

// Conservative DrawItem frustum test: items with null mesh or missing localBounds() are never culled.
[[nodiscard]] bool overlapsViewFrustum(const std::array<float, 16>& clip, const DrawItem& item) noexcept;

}  // namespace atlantis::renderer
