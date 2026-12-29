#pragma once

#include <atlantis/world/vec3.h>

#include <cstdint>

namespace atlantis::world {

enum class LightKind { Directional, Point, Area };
enum class AreaEmissionMode : std::uint32_t { DirectAndGi = 0, GiOnly = 1, DirectOnly = 2 };

// See docs/specs/0019-lighting-foundation.md D2, docs/plans/0019-lighting-foundation.md
// P1, and ADR 0380 D1. Orientation/position are derived from the entity world matrix:
// normalize(-column2) for Directional/Area normal, column3 for Point/Area center.
struct Light {
  LightKind kind = LightKind::Directional;
  Vec3 color{1.0f, 1.0f, 1.0f};  // each component in [0, 1]
  float intensity = 1.0f;         // finite, >= 0
  float range = 0.0f;             // Point/Area; 0 for Directional
  // Applied scene values only, outside the mutable runtime component schema.
  float shadowDepthOffset = 0.0f;
  float shadowWidth = 16.0f;
  bool shadowPcf = false;
  float shadowCascadeDistance = 0.0f;
  float areaWidth = 0.0f;
  float areaHeight = 0.0f;
  bool areaTwoSided = false;
  AreaEmissionMode areaMode = AreaEmissionMode::DirectAndGi;
};

}  // namespace atlantis::world
