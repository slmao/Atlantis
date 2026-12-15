#include <atlantis/renderer/frustum_culling.h>

#include <array>
#include <cmath>
#include <cstddef>
#include <numeric>

namespace atlantis::renderer {
namespace {

constexpr float kFrustumSupportEpsilon = -0.0001f;

[[nodiscard]] std::array<float, 16> multiplyMat4(const std::array<float, 16>& a,
                                                 const std::array<float, 16>& b) noexcept {
  std::array<float, 16> out{};
  for (std::size_t col = 0; col < 4; ++col) {
    for (std::size_t row = 0; row < 4; ++row) {
      float sum = 0.0f;
      for (std::size_t k = 0; k < 4; ++k) {
        sum += a[k * 4 + row] * b[col * 4 + k];
      }
      out[col * 4 + row] = sum;
    }
  }
  return out;
}

[[nodiscard]] bool allFinite(const std::array<float, 16>& m) noexcept {
  for (float v : m) {
    if (!std::isfinite(v)) return false;
  }
  return true;
}

[[nodiscard]] bool validBounds(const MeshLocalBounds& bounds) noexcept {
  for (std::size_t i = 0; i < 3; ++i) {
    if (!std::isfinite(bounds.minimum[i]) || !std::isfinite(bounds.maximum[i])) return false;
    if (bounds.minimum[i] > bounds.maximum[i]) return false;
  }
  return true;
}

}  // namespace

bool overlapsClipBox(const std::array<float, 16>& objectToClip, const MeshLocalBounds& bounds) noexcept {
  if (!allFinite(objectToClip) || !validBounds(bounds)) return true;

  // Six Vulkan clip-space half-spaces:
  //   x + w >= 0, -x + w >= 0, y + w >= 0, -y + w >= 0, z >= 0, -z + w >= 0.
  constexpr std::array<std::array<float, 4>, 6> kClipPlanes{{
      {1.0f, 0.0f, 0.0f, 1.0f},
      {-1.0f, 0.0f, 0.0f, 1.0f},
      {0.0f, 1.0f, 0.0f, 1.0f},
      {0.0f, -1.0f, 0.0f, 1.0f},
      {0.0f, 0.0f, 1.0f, 0.0f},
      {0.0f, 0.0f, -1.0f, 1.0f},
  }};

  for (const auto& plane : kClipPlanes) {
    float support = std::inner_product(plane.begin(), plane.end(), objectToClip.begin() + 12, 0.0f);
    for (std::size_t axis = 0; axis < 3; ++axis) {
      const float coeff = std::inner_product(plane.begin(), plane.end(), objectToClip.begin() + axis * 4, 0.0f);
      support += coeff * (coeff < 0.0f ? bounds.minimum[axis] : bounds.maximum[axis]);
    }
    if (support < kFrustumSupportEpsilon) return false;
  }
  return true;
}

bool overlapsViewFrustum(const std::array<float, 16>& clip, const std::array<float, 16>& world,
                         const MeshLocalBounds& bounds) noexcept {
  if (!allFinite(clip) || !allFinite(world) || !validBounds(bounds)) return true;
  return overlapsClipBox(multiplyMat4(clip, world), bounds);
}

bool overlapsViewFrustum(const std::array<float, 16>& clip, const std::array<float, 16>& world,
                         const std::array<float, 3>& minimum, const std::array<float, 3>& maximum) noexcept {
  return overlapsViewFrustum(clip, world, MeshLocalBounds{minimum, maximum});
}

bool overlapsViewFrustum(const std::array<float, 16>& clip, const DrawItem& item) noexcept {
  if (item.mesh == nullptr) return true;
  const auto& bounds = item.mesh->localBounds();
  if (!bounds.has_value()) return true;
  return overlapsViewFrustum(clip, item.objectToWorld, *bounds);
}

}  // namespace atlantis::renderer
