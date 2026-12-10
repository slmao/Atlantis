#pragma once

#include <atlantis/runtime/scene_extraction.h>

namespace atlantis::runtime::detail {

inline constexpr float kTemporalJitterAmplitude = 0.22f;

inline Mat4 temporalFrustumClip(Mat4 clip, float width, float height) {
  // The centered sequence stays within half the amplitude in raster pixels.
  const float xScale = width / (width + kTemporalJitterAmplitude);
  const float yScale = height / (height + kTemporalJitterAmplitude);
  for (std::size_t column = 0; column < 4; ++column) {
    clip[column * 4] *= xScale;
    clip[column * 4 + 1] *= yScale;
  }
  return clip;
}

inline Mat4 offsetRelativeProjection(Mat4 inverse, const Mat4& projection) {
  for (std::size_t row = 0; row < 3; ++row) {
    inverse[12 + row] += inverse[row] * projection[8] + inverse[4 + row] * projection[9];
  }
  return inverse;
}

inline float temporalHalton(unsigned sample, unsigned base) {
  float value = 0.0f;
  float fraction = 1.0f;
  for (; sample; sample /= base) {
    fraction /= static_cast<float>(base);
    value += fraction * static_cast<float>(sample % base);
  }
  return value;
}

inline Mat4 previousClipFromView(const Mat4& previousClip, const Mat4& view,
                         const CameraWorldPositionData& position) {
  const Mat4 inverse{
      view[0], view[4], view[8], 0, view[1], view[5], view[9], 0,
      view[2], view[6], view[10], 0, position.x, position.y, position.z, 1};
  Mat4 output{};
  for (std::size_t col = 0; col < 4; ++col)
    for (std::size_t row = 0; row < 4; ++row)
      for (std::size_t k = 0; k < 4; ++k)
        output[col * 4 + row] += previousClip[k * 4 + row] * inverse[col * 4 + k];
  return output;
}

inline bool temporalCut(const Mat4& oldWorld, const Mat4& world, const Mat4& oldView, const Mat4& view) {
  float distanceSquared = 0.0f;
  float trace = 0.0f;
  for (std::size_t axis = 0; axis < 3; ++axis) {
    const float delta = oldWorld[12 + axis] - world[12 + axis];
    distanceSquared += delta * delta;
    for (std::size_t col = 0; col < 3; ++col)
      trace += oldView[col * 4 + axis] * view[col * 4 + axis];
  }
  return distanceSquared > 1.0f || trace < 2.87938524f; // 1 + 2*cos(20 degrees)
}

} // namespace atlantis::runtime::detail
