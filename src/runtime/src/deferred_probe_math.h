#pragma once

#include <atlantis/runtime/scene_extraction.h>

namespace atlantis::runtime {

// Apply inverse view rotation and inverse projection before adding the camera
// translation. The relative form keeps the large depth coefficients out of XYZ.
inline Mat4 inverseProbeRelativeProjection(const CameraMatrices& camera) noexcept {
  const auto& p = camera.projection;
  const auto& v = camera.view;
  return {v[0] / p[0], v[4] / p[0], v[8] / p[0], 0.0f,
          v[1] / p[5], v[5] / p[5], v[9] / p[5], 0.0f,
          0.0f, 0.0f, 0.0f, 0.0f,
          -v[2], -v[6], -v[10], 0.0f};
}
}
