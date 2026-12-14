#pragma once

#include <array>
#include <cstdint>
#include <optional>
#include <span>

namespace atlantis::renderer {

struct PlanarSurface {
  std::array<std::array<float, 3>, 3> triangle{};
  std::array<float, 3> minimum{};
  std::array<float, 3> maximum{};
};

struct PlanarView {
  std::array<float, 16> view{};
  std::array<float, 16> projection{};
  std::array<float, 3> position{};
  std::array<float, 16> worldToClip{};
  std::array<float, 4> screenToUv{};
  std::array<std::uint32_t, 2> extent{};
};

[[nodiscard]] std::optional<PlanarSurface> findPlanarSurface(std::span<const std::array<float, 3>> positions,
                                                             std::span<const std::uint32_t> indices);

[[nodiscard]] std::optional<PlanarView> makePlanarView(const PlanarSurface& surface,
                                                       const std::array<float, 16>& world,
                                                       const std::array<float, 16>& cameraView,
                                                       const std::array<float, 16>& cameraProjection,
                                                       const std::array<float, 3>& eye, std::uint32_t width,
                                                       std::uint32_t height);

[[nodiscard]] std::array<float, 16> cameraViewProjection(const std::array<float, 16>& view,
                                                         const std::array<float, 16>& projection) noexcept;

[[nodiscard]] bool overlapsPlanarFrustum(const std::array<float, 16>& clip, const std::array<float, 16>& world,
                                         const std::array<float, 3>& minimum,
                                         const std::array<float, 3>& maximum) noexcept;

// Apply inverse view rotation and inverse projection before adding camera translation.
// The relative form keeps large depth coefficients out of XYZ.
[[nodiscard]] inline std::array<float, 16> inverseRelativeProjection(const std::array<float, 16>& view,
                                                                     const std::array<float, 16>& projection) noexcept {
  const auto& p = projection;
  const auto& v = view;
  return {v[0] / p[0], v[4] / p[0], v[8] / p[0], 0.0f,
          v[1] / p[5], v[5] / p[5], v[9] / p[5], 0.0f,
          0.0f, 0.0f, 0.0f, 0.0f,
          -v[2], -v[6], -v[10], 0.0f};
}

}  // namespace atlantis::renderer
