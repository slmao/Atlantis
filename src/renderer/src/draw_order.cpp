#include <atlantis/renderer/draw_order.h>

#include <algorithm>
#include <cstddef>
#include <tuple>

#include <atlantis/assert.h>

namespace atlantis::renderer {

std::vector<std::uint32_t> computeDrawOrder(std::span<const DrawSortInput> items,
                                            const std::optional<std::array<float, 3>>& cameraWorldPosition) {
  std::vector<std::uint32_t> order;
  order.reserve(items.size());
  std::vector<std::uint32_t> blended;
  std::vector<std::uint32_t> additive;
  for (std::size_t i = 0; i < items.size(); ++i) {
    if (!items[i].visible) continue;
    if (items[i].additive) {
      additive.push_back(static_cast<std::uint32_t>(i));
    } else if (items[i].blended) {
      blended.push_back(static_cast<std::uint32_t>(i));
    } else {
      order.push_back(static_cast<std::uint32_t>(i));
    }
  }

  // Spec 0198 / ADR 0239 D2: deterministic, ASLR-independent state sorting for
  // visible non-transparent draws: Opaque before Mask, then first-seen pipeline,
  // material, and mesh ordinals, stably preserving caller order within ties.
  std::stable_sort(order.begin(), order.end(), [&](std::uint32_t lhs, std::uint32_t rhs) {
    const DrawSortInput& a = items[lhs];
    const DrawSortInput& b = items[rhs];
    return std::tie(a.alphaMasked, a.pipelineRank, a.materialRank, a.meshRank) <
           std::tie(b.alphaMasked, b.pipelineRank, b.materialRank, b.meshRank);
  });

  if (!blended.empty()) {
    if (!cameraWorldPosition.has_value()) {
      ATLANTIS_CHECK_MSG(false, "computeDrawOrder(): blended draw items require a camera world position");
    } else {
      const std::array<float, 3>& camera = *cameraWorldPosition;
      const auto squaredDistance = [&](std::uint32_t index) {
        const std::array<float, 3>& point = items[index].worldSortPoint;
        const float dx = point[0] - camera[0];
        const float dy = point[1] - camera[1];
        const float dz = point[2] - camera[2];
        return dx * dx + dy * dy + dz * dz;
      };
      // Farthest first; stable, so equal distances keep input order.
      std::stable_sort(blended.begin(), blended.end(), [&](std::uint32_t lhs, std::uint32_t rhs) {
        return squaredDistance(lhs) > squaredDistance(rhs);
      });
    }
    order.insert(order.end(), blended.begin(), blended.end());
  }

  // Spec 0261 R3 / ADR 0298 D2: commutative linear-HDR additive FX sorted by
  // first-seen pipeline, material, and mesh ordinals after Blend draws.
  if (!additive.empty()) {
    std::stable_sort(additive.begin(), additive.end(), [&](std::uint32_t lhs, std::uint32_t rhs) {
      const DrawSortInput& a = items[lhs];
      const DrawSortInput& b = items[rhs];
      return std::tie(a.pipelineRank, a.materialRank, a.meshRank) <
             std::tie(b.pipelineRank, b.materialRank, b.meshRank);
    });
    order.insert(order.end(), additive.begin(), additive.end());
  }
  return order;
}

std::vector<std::uint32_t> computeShadowCasterOrder(std::span<const ShadowCasterSortInput> items) {
  std::vector<std::uint32_t> order;
  order.reserve(items.size());
  for (std::size_t i = 0; i < items.size(); ++i) {
    if (items[i].visible) order.push_back(static_cast<std::uint32_t>(i));
  }
  std::stable_sort(order.begin(), order.end(), [&](std::uint32_t lhs, std::uint32_t rhs) {
    return std::tie(items[lhs].pipelineRank, items[lhs].meshRank) <
           std::tie(items[rhs].pipelineRank, items[rhs].meshRank);
  });
  return order;
}

}  // namespace atlantis::renderer
