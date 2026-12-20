#pragma once

#include <array>
#include <cstddef>

namespace atlantis::renderer {

// Spec 0234 / ADR 0275 D1: full-pixel mean-centered 8-phase Halton (2,3) span (max |x|=0.430, max |y|=0.389 < 0.5 px).
inline constexpr float kTemporalJitterAmplitude = 1.0f;

inline std::array<float, 16> temporalFrustumClip(std::array<float, 16> clip, float width, float height) noexcept {
  // The centered sequence stays within half the amplitude in raster pixels.
  const float xScale = width / (width + kTemporalJitterAmplitude);
  const float yScale = height / (height + kTemporalJitterAmplitude);
  for (std::size_t column = 0; column < 4; ++column) {
    clip[column * 4] *= xScale;
    clip[column * 4 + 1] *= yScale;
  }
  return clip;
}

inline std::array<float, 16> offsetRelativeProjection(std::array<float, 16> inverse,
                                                      const std::array<float, 16>& projection) noexcept {
  for (std::size_t row = 0; row < 3; ++row) {
    inverse[12 + row] += inverse[row] * projection[8] + inverse[4 + row] * projection[9];
  }
  return inverse;
}

inline float temporalHalton(unsigned sample, unsigned base) noexcept {
  float value = 0.0f;
  float fraction = 1.0f;
  for (; sample; sample /= base) {
    fraction /= static_cast<float>(base);
    value += fraction * static_cast<float>(sample % base);
  }
  return value;
}

inline std::array<float, 16> previousClipFromView(const std::array<float, 16>& previousClip,
                                                  const std::array<float, 16>& view,
                                                  const std::array<float, 3>& position) noexcept {
  const std::array<float, 16> inverse{
      view[0], view[4], view[8], 0.0f, view[1], view[5], view[9], 0.0f,
      view[2], view[6], view[10], 0.0f, position[0], position[1], position[2], 1.0f};
  std::array<float, 16> output{};
  for (std::size_t col = 0; col < 4; ++col) {
    for (std::size_t row = 0; row < 4; ++row) {
      for (std::size_t k = 0; k < 4; ++k) {
        output[col * 4 + row] += previousClip[k * 4 + row] * inverse[col * 4 + k];
      }
    }
  }
  return output;
}

inline bool temporalCut(const std::array<float, 16>& oldWorld, const std::array<float, 16>& world,
                        const std::array<float, 16>& oldView, const std::array<float, 16>& view) noexcept {
  float distanceSquared = 0.0f;
  float trace = 0.0f;
  for (std::size_t axis = 0; axis < 3; ++axis) {
    const float delta = oldWorld[12 + axis] - world[12 + axis];
    distanceSquared += delta * delta;
    for (std::size_t col = 0; col < 3; ++col) {
      trace += oldView[col * 4 + axis] * view[col * 4 + axis];
    }
  }
  return distanceSquared > 1.0f || trace < 2.87938524f;  // 1 + 2*cos(20 degrees)
}

}  // namespace atlantis::renderer
